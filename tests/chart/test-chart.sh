#!/usr/bin/env bash
# AB#4924 E3 — automated guard for what the octo-mesh-adapter chart hands an adapter POOL MEMBER.
#
# Decision E3 (2026-10-07): a pool member gets the IronOCR licence, and NEVER the installation's
# database/admin/CrateDB passwords or the SECRET attribute key ring. A member executes work for
# tenants other than the one that owns it; a standing installation-wide credential would make the
# per-lease credential decorative. The communication operator already withholds the cluster-secret
# tier from an AdapterPool (WorkloadReconciler.AppendClusterSecrets, pinned by the operator's
# AppendClusterSecretsTests); this script pins the chart's half, so neither layer relies on the other.
#
# Renders the chart with `helm template` (no cluster needed) and asserts on the WHOLE render — env
# vars AND the chart-owned Secret — for:
#   member   (operator shape: secrets as valueFrom maps)        IronOCR yes; DB passwords, key ring no
#   member   (hand-written shape: plaintext secrets)            same, and the sentinels nowhere, not
#                                                               even base64-encoded in the Secret
#   dedicated (positive control)                                DB passwords and key ring present
#
# Requirements: bash, helm >= 3, base64. Exit code 0 = all assertions hold.
# Usage:        tests/chart/test-chart.sh            (from anywhere)
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
chart="$here/../../src/charts/octo-mesh-adapter"
failures=0
checks=0

render() { # $1 = release name, rest = helm args
  local release="$1"; shift
  helm template "$release" "$chart" "$@" 2>/dev/null
}

pass() { checks=$((checks + 1)); }
fail() { checks=$((checks + 1)); failures=$((failures + 1)); echo "  FAIL: $*" >&2; }

expect_contains() { # $1 = label, $2 = render, $3 = fixed string
  if grep -qF -- "$3" <<<"$2"; then pass; else fail "$1: expected '$3' in the render"; fi
}

allow_list_value() { # $1 = render: the value line after OCTO_ADAPTER__MCPSERVERALLOWLIST, or nothing
  { grep -A1 -- "name: OCTO_ADAPTER__MCPSERVERALLOWLIST" <<<"$1" | grep -- "value:" | sed 's/^ *//'; } || true
}

expect_allow_list_value() { # $1 = label, $2 = render, $3 = the expected value line
  local rendered_value
  rendered_value="$(allow_list_value "$2")"
  if [[ "$rendered_value" == "$3" ]]; then pass; else fail "$1: expected '$3', rendered '$rendered_value'"; fi
}

expect_absent() { # $1 = label, $2 = render, $3 = fixed string
  if grep -qF -- "$3" <<<"$2"; then
    fail "$1: '$3' must not appear in the render:"
    grep -nF -- "$3" <<<"$2" | sed 's/^/        /' >&2
  else
    pass
  fi
}

expect_env() { # $1 = label, $2 = render, $3 = env name, $4 = expected value (the line after the name)
  local actual
  actual="$(grep -A1 -F -- "- name: $3" <<<"$2" | sed -n 's/^ *value: "\(.*\)"$/\1/p' | head -n1)"
  if [[ "$actual" == "$4" ]]; then pass; else fail "$1: expected $3=$4, got '$actual'"; fi
}

b64() { printf '%s' "$1" | base64 | tr -d '\n'; }

forbidden_env=(
  OCTO_SYSTEM__DATABASEUSERPASSWORD
  OCTO_SYSTEM__ADMINUSERPASSWORD
  OCTO_ADAPTER__STREAMDATAPASSWORD
  OCTO_SECRETENCRYPTION__
  OCTO_ADAPTER__DEDICATEDTENANTID
)
sentinels=(
  SENTINEL-DATABASE-USER-PASSWORD
  SENTINEL-DATABASE-ADMIN-PASSWORD
  SENTINEL-STREAMDATA-PASSWORD
  SENTINEL-KEYRING-K1
  SENTINEL-KEYRING-LEGACY-V1
)
forbidden_secret_keys=(databaseUser: databaseAdmin: streamDataPassword: secretEncryptionKey- secretEncryptionLegacyV1Key:)

assert_member() { # $1 = label, $2 = render
  local label="$1" out="$2"
  [[ -n "$out" ]] || { fail "$label: helm template rendered nothing (or failed)"; return; }
  expect_contains "$label" "$out" "OCTO_ADAPTERPOOL__ADAPTERPOOLTENANTID"
  expect_contains "$label" "$out" "OCTO_ADAPTERPOOL__ADAPTERPOOLRTID"
  expect_contains "$label" "$out" "OCTO_ADAPTER__IRONOCRLICENSEKEY"
  for v in "${forbidden_env[@]}"; do expect_absent "$label" "$out" "$v"; done
  for v in "${forbidden_secret_keys[@]}"; do expect_absent "$label" "$out" "$v"; done
  for s in "${sentinels[@]}"; do
    expect_absent "$label" "$out" "$s"
    expect_absent "$label (base64)" "$out" "$(b64 "$s")"
  done
}

echo "octo-mesh-adapter chart: E3 pool member secrets"

# 1. Member, operator shape (valueFrom maps for broker/client/IronOCR, sentinels for the rest).
member_operator="$(render member -f "$here/member-values.yaml")"
assert_member "member (operator shape)" "$member_operator"

# 2. Member, hand-written shape: every secret plaintext, so the chart-owned Secret IS rendered.
member_plain="$(render member -f "$here/member-values.yaml" \
  --set secrets.rabbitmq=plain-broker-password \
  --set secrets.serviceAccountClientSecret=plain-client-secret \
  --set secrets.ironOcrLicenseKey=plain-ironocr-key)"
assert_member "member (plaintext shape)" "$member_plain"
expect_contains "member (plaintext shape)" "$member_plain" "kind: Secret"
expect_contains "member (plaintext shape)" "$member_plain" "ironOcrLicenseKey"
expect_contains "member (plaintext shape)" "$member_plain" "rabbitmq: $(printf '"%s"' "$(b64 plain-broker-password)")"

# 3. Dedicated adapter — positive control: everything the member is denied is rendered here.
dedicated="$(render dedicated -f "$here/dedicated-values.yaml")"
[[ -n "$dedicated" ]] || fail "dedicated: helm template rendered nothing (or failed)"
for v in OCTO_SYSTEM__DATABASEUSERPASSWORD OCTO_SYSTEM__ADMINUSERPASSWORD OCTO_ADAPTER__STREAMDATAPASSWORD \
         OCTO_SECRETENCRYPTION__KEYS__k1 OCTO_SECRETENCRYPTION__ACTIVEKEYID OCTO_SECRETENCRYPTION__LEGACYV1KEY \
         OCTO_ADAPTER__IRONOCRLICENSEKEY OCTO_ADAPTER__DEDICATEDTENANTID; do
  expect_contains "dedicated" "$dedicated" "$v"
done
expect_absent "dedicated" "$dedicated" "OCTO_ADAPTERPOOL__"

# 4. Dedicated, plaintext key ring: the chart-owned Secret carries it (the member must not).
dedicated_plain="$(render dedicated -f "$here/dedicated-values.yaml" \
  --set secrets.databaseUser=SENTINEL-DATABASE-USER-PASSWORD \
  --set secrets.secretEncryption.keys.k1=SENTINEL-KEYRING-K1)"
expect_contains "dedicated (plaintext shape)" "$dedicated_plain" "databaseUser: \"$(b64 SENTINEL-DATABASE-USER-PASSWORD)\""
expect_contains "dedicated (plaintext shape)" "$dedicated_plain" "secretEncryptionKey-k1: \"$(b64 SENTINEL-KEYRING-K1)\""

# AB#9824 — runtime read guard: Warn (log-only) by default for every adapter; an override renders as given.
for label in member dedicated; do
  [[ "$label" == member ]] && out="$member_operator" || out="$dedicated"
  expect_env "$label (read guard default)" "$out" OCTO_RUNTIMEREADGUARD__MODE Warn
  expect_env "$label (read guard default)" "$out" OCTO_RUNTIMEREADGUARD__MAXTAKE 1000
done
read_guard_off="$(render dedicated -f "$here/dedicated-values.yaml" \
  --set runtimeReadGuard.mode=Off --set runtimeReadGuard.maxTake=500)"
expect_env "dedicated (read guard override)" "$read_guard_off" OCTO_RUNTIMEREADGUARD__MODE Off
expect_env "dedicated (read guard override)" "$read_guard_off" OCTO_RUNTIMEREADGUARD__MAXTAKE 500
# A values file with unquoted `mode: Off` (YAML bool false) must render Off, and a large maxTake an integer.
read_guard_file="$(render dedicated -f "$here/dedicated-values.yaml" -f "$here/read-guard-values.yaml")"
expect_env "dedicated (read guard values file)" "$read_guard_file" OCTO_RUNTIMEREADGUARD__MODE Off
expect_env "dedicated (read guard values file)" "$read_guard_file" OCTO_RUNTIMEREADGUARD__MAXTAKE 1000000
# A maxTake that is not a whole number of at least 1 fails the render (int64 would make it 0: every read unbounded).
for bad in abc 0 -5 true; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "runtimeReadGuard.maxTake=$bad" >/dev/null 2>&1; then
    fail "read guard maxTake=$bad: the render must fail"
  else
    pass
  fi
done
read_guard_null="$(render dedicated -f "$here/dedicated-values.yaml" --set runtimeReadGuard.maxTake=null)"
expect_env "dedicated (read guard maxTake null)" "$read_guard_null" OCTO_RUNTIMEREADGUARD__MAXTAKE 1000
# AB#8911 - the read caps are rendered only when set (default: no cap on any adapter); Enforce renders as given;
# a cap that is not a whole number of at least 1 fails the render.
for label in member dedicated; do
  [[ "$label" == member ]] && out="$member_operator" || out="$dedicated"
  expect_absent "$label (read cap default)" "$out" "OCTO_RUNTIMEREADGUARD__DEFAULTTAKE"
  expect_absent "$label (read cap default)" "$out" "OCTO_RUNTIMEREADGUARD__MAXRESULTTAKE"
done
read_cap="$(render dedicated -f "$here/dedicated-values.yaml" --set runtimeReadGuard.mode=Enforce \
  --set runtimeReadGuard.defaultTake=250 --set runtimeReadGuard.maxResultTake=100000)"
expect_env "dedicated (read cap)" "$read_cap" OCTO_RUNTIMEREADGUARD__MODE Enforce
expect_env "dedicated (read cap)" "$read_cap" OCTO_RUNTIMEREADGUARD__DEFAULTTAKE 250
expect_env "dedicated (read cap)" "$read_cap" OCTO_RUNTIMEREADGUARD__MAXRESULTTAKE 100000
read_cap_null="$(render dedicated -f "$here/dedicated-values.yaml" --set runtimeReadGuard.defaultTake=null)"
expect_absent "dedicated (read cap null)" "$read_cap_null" "OCTO_RUNTIMEREADGUARD__DEFAULTTAKE"
for key in defaultTake maxResultTake; do
  for bad in abc 0 -5 true; do
    if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "runtimeReadGuard.$key=$bad" >/dev/null 2>&1; then
      fail "read cap $key=$bad: the render must fail"
    else
      pass
    fi
  done
done
# Every read guard number must be what the engine can bind (Int32): a fractional value (int64 would cut
# 250.5 to 250) or a value above 2147483647 (the engine's binding of the whole section would fail) fails the render;
# 2147483647 itself renders. --set passes 250.5, 1e+06 and leading zeros as strings (the regex refuses them) and the
# large values as int64; --set-json and a values file pass a fraction as float64 (the floor check refuses it). A string
# with a leading zero ("08", "0100") must fail too: int64 would read it as octal (08 -> 0, 0100 -> 64).
for key in maxTake defaultTake maxResultTake; do
  for bad in 250.5 0.5 2147483648 3000000000 1e+06 08 0100 007 00; do
    if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "runtimeReadGuard.$key=$bad" >/dev/null 2>&1; then
      fail "read guard $key=$bad: the render must fail"
    else
      pass
    fi
  done
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-json "runtimeReadGuard.$key=250.5" >/dev/null 2>&1; then
    fail "read guard $key=250.5 (--set-json, float64): the render must fail"
  else
    pass
  fi
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "runtimeReadGuard.$key=08" >/dev/null 2>&1; then
    fail "read guard $key=\"08\" (string): the render must fail"
  else
    pass
  fi
  out="$(render dedicated -f "$here/dedicated-values.yaml" --set "runtimeReadGuard.$key=2147483647")"
  env_name="OCTO_RUNTIMEREADGUARD__$(printf '%s' "$key" | tr '[:lower:]' '[:upper:]')"
  expect_env "dedicated (read guard $key=2147483647)" "$out" "$env_name" 2147483647
done
if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f "$here/read-guard-fraction-values.yaml" >/dev/null 2>&1; then
  fail "read guard values file with a fractional defaultTake: the render must fail"
else
  pass
fi
fraction_error="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f "$here/read-guard-fraction-values.yaml" 2>&1 >/dev/null || true)"
expect_contains "read guard fractional defaultTake (error names the key)" "$fraction_error" "runtimeReadGuard.defaultTake must be a whole number from 1 to 2147483647"

# Lower bound of the read guard mode: the communication operator projects the cluster's mode as
# runtimeReadGuard.mode (context values, lowest layer) and passes it as runtimeReadGuard.minimumMode with --set.
# The adapter runs the higher of the two (Off < Warn < Enforce): a ValueOverride may raise it, never lower it.
for label in member dedicated; do
  [[ "$label" == member ]] && out="$member_operator" || out="$dedicated"
  expect_absent "$label (read guard bound default: nothing rendered)" "$out" "MINIMUMMODE"
done
for case in "Enforce||Enforce" "Enforce|Off|Enforce" "Enforce|Warn|Enforce" "Enforce|Enforce|Enforce" \
            "Warn|Off|Warn" "Warn||Warn" "Warn|Enforce|Enforce" "Off|Off|Off" "Off||Warn" "Off|Enforce|Enforce" \
            "|Off|Off" "|Warn|Warn" "|Enforce|Enforce" "||Warn"; do
  IFS='|' read -r floor mode want <<<"$case"
  # The operator's shape: the workload's own value (here a ValueOverride, values file) under the --set bound.
  args=(-f "$here/dedicated-values.yaml")
  [[ -n "$mode" ]] && args+=(-f /dev/stdin)
  [[ -n "$floor" ]] && args+=(--set-string "runtimeReadGuard.minimumMode=$floor")
  out="$(render dedicated "${args[@]}" <<<"runtimeReadGuard: {\"mode\": \"$mode\", \"minimumMode\": \"Off\"}")"
  expect_env "dedicated (read guard bound '$floor', adapter '$mode')" "$out" OCTO_RUNTIMEREADGUARD__MODE "$want"
  if [[ "$(grep -c 'name: OCTO_RUNTIMEREADGUARD__MODE' <<<"$out")" == 1 ]]; then pass; else fail "read guard bound '$floor', adapter '$mode': rendered more or less than once"; fi
done
# The operator's full shape: cluster Enforce with both caps, a ValueOverride trying Warn.
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set runtimeReadGuard.minimumMode=Enforce \
  <<<'runtimeReadGuard: {"mode": "Warn", "defaultTake": 1000, "maxResultTake": 5000}')"
expect_env "dedicated (cluster Enforce, ValueOverride Warn)" "$out" OCTO_RUNTIMEREADGUARD__MODE Enforce
expect_env "dedicated (cluster Enforce, ValueOverride Warn)" "$out" OCTO_RUNTIMEREADGUARD__DEFAULTTAKE 1000
expect_env "dedicated (cluster Enforce, ValueOverride Warn)" "$out" OCTO_RUNTIMEREADGUARD__MAXRESULTTAKE 5000
# Unquoted Off in a values file (YAML 1.1 boolean false): as mode it renders Off, under a bound it cannot lower it.
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set runtimeReadGuard.minimumMode=Enforce <<<'runtimeReadGuard: {mode: Off}')"
expect_env "dedicated (unquoted Off under bound Enforce)" "$out" OCTO_RUNTIMEREADGUARD__MODE Enforce
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin <<<'runtimeReadGuard: {mode: Warn, minimumMode: Off}')"
expect_env "dedicated (unquoted Off as bound)" "$out" OCTO_RUNTIMEREADGUARD__MODE Warn
# The engine binds the mode case-insensitively; the chart accepts any case and renders the canonical spelling.
out="$(render dedicated -f "$here/dedicated-values.yaml" --set runtimeReadGuard.mode=warn --set runtimeReadGuard.minimumMode=ENFORCE)"
expect_env "dedicated (letter case)" "$out" OCTO_RUNTIMEREADGUARD__MODE Enforce
out="$(render dedicated -f "$here/dedicated-values.yaml" --set runtimeReadGuard.mode=enforce)"
expect_env "dedicated (letter case, no bound)" "$out" OCTO_RUNTIMEREADGUARD__MODE Enforce
# An unknown mode or bound fails the render (the engine would run it as Warn and undercut an Enforce bound).
for key in mode minimumMode; do
  for bad in Enforced Strict Audit AuditOnly 1 0; do
    if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "runtimeReadGuard.$key=$bad" >/dev/null 2>&1; then
      fail "read guard $key=$bad: the render must fail"
    else
      pass
    fi
  done
  err="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "runtimeReadGuard.$key=Enforced" 2>&1 >/dev/null || true)"
  expect_contains "read guard $key=Enforced (error names the key)" "$err" "runtimeReadGuard.$key must be Off, Warn or Enforce"
done

# AB#10093 - default writer mode of the runtime engine: AuditOnly by default for every adapter (also a pool member),
# the operator's projection or a ValueOverride renders as given, anything else fails the render.
for label in member dedicated; do
  [[ "$label" == member ]] && out="$member_operator" || out="$dedicated"
  expect_env "$label (default writer mode default)" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE AuditOnly
done
for mode in Off AuditOnly Enforce; do
  out="$(render dedicated -f "$here/dedicated-values.yaml" --set "dataPermissions.defaultWriteMode=$mode")"
  expect_env "dedicated (default writer mode $mode)" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE "$mode"
  if [[ "$(grep -c 'name: OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE' <<<"$out")" == 1 ]]; then pass; else fail "default writer mode $mode: rendered more or less than once"; fi
done
out="$(render dedicated -f "$here/dedicated-values.yaml" --set dataPermissions.defaultWriteMode=null)"
expect_env "dedicated (default writer mode null)" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE AuditOnly
# The operator's context file (quoted strings, lowest layer) and a ValueOverride on top: the override wins.
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set dataPermissions.defaultWriteMode=AuditOnly <<<'dataPermissions: {"defaultWriteMode": "Enforce"}')"
expect_env "dedicated (ValueOverride over the operator's mode)" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE AuditOnly
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin <<<'dataPermissions: {"defaultWriteMode": "Enforce"}')"
expect_env "dedicated (operator's mode Enforce)" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE Enforce
for bad in enforce LogOnly true 1 "Enforce "; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "dataPermissions.defaultWriteMode=$bad" >/dev/null 2>&1; then
    fail "default writer mode '$bad': the render must fail"
  else
    pass
  fi
done
err="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f /dev/stdin <<<'dataPermissions: {defaultWriteMode: Off}' 2>&1 >/dev/null || true)"
if grep -qF 'in quotes' <<<"$err"; then pass; else fail "default writer mode unquoted Off: expected the YAML boolean hint, got '$err'"; fi
# Odin's decision on AB#10093: the operator's lower bound (--set, beats every values file) wins over a lower
# per-adapter mode; a higher per-adapter mode stays.
for case in "Enforce Off Enforce" "Enforce AuditOnly Enforce" "AuditOnly Off AuditOnly" "AuditOnly Enforce Enforce" "Off Off Off" "Off Enforce Enforce" "Enforce '' Enforce"; do
  read -r floor mode want <<<"$case"
  [[ "$mode" == "''" ]] && mode=""
  out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set "dataPermissions.minimumWriteMode=$floor" <<<"dataPermissions: {\"defaultWriteMode\": \"$mode\", \"minimumWriteMode\": \"Off\"}")"
  expect_env "dedicated (bound $floor, adapter '$mode')" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE "$want"
done
for bad in enforce LogOnly true 1; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "dataPermissions.minimumWriteMode=$bad" >/dev/null 2>&1; then
    fail "write mode bound '$bad': the render must fail"
  else
    pass
  fi
done
# A typed bound (plain --set: YAML boolean or integer) never renders Off; it fails the render.
for bad in false true 0 2; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "dataPermissions.minimumWriteMode=$bad" >/dev/null 2>&1; then
    fail "typed write mode bound '$bad': the render must fail"
  else
    pass
  fi
done
# dataPermissions that is neither unset nor a map fails (no silent fallback to an empty map).
for bad in false 0; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "dataPermissions=$bad" >/dev/null 2>&1; then
    fail "dataPermissions=$bad: the render must fail"
  else
    pass
  fi
done
if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "dataPermissions=" >/dev/null 2>&1; then
  fail "dataPermissions empty string: the render must fail"
else
  pass
fi
for bad in "dataPermissions.defaultWritesMode=Enforce" "dataPermissions.defaultWriters.mode=Enforce" "dataPermissions=Enforce"; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "$bad" >/dev/null 2>&1; then
    fail "default writer mode key '$bad': the render must fail"
  else
    pass
  fi
done

# AB#10577 - mode of the per-type writer sets: nothing rendered by default (engine default AuditOnly, no adapter
# changes); the operator's projection and bound render as given; a ValueOverride may raise, never lower the mode.
TR=OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE
for label in member dedicated; do
  [[ "$label" == member ]] && out="$member_operator" || out="$dedicated"
  expect_absent "$label (type roles mode default: nothing rendered)" "$out" "$TR"
done
for mode in Off AuditOnly Enforce; do
  # The operator's shape: the cluster's mode as projection (context file) and as the bound (--set).
  out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set "dataPermissions.minimumTypeRolesMode=$mode" <<<"dataPermissions: {\"typeRolesMode\": \"$mode\"}")"
  expect_env "dedicated (operator type roles mode $mode)" "$out" "$TR" "$mode"
  if [[ "$(grep -c "name: $TR" <<<"$out")" == 1 ]]; then pass; else fail "type roles mode $mode: rendered more or less than once"; fi
  expect_env "dedicated (type roles $mode leaves the default writer mode)" "$out" OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE AuditOnly
done
out="$(render dedicated -f "$here/dedicated-values.yaml" --set dataPermissions.typeRolesMode=null)"
expect_absent "dedicated (type roles mode null: nothing rendered)" "$out" "$TR"
out="$(render dedicated -f "$here/dedicated-values.yaml" --set-string dataPermissions.typeRolesMode= --set-string dataPermissions.minimumTypeRolesMode=)"
expect_absent "dedicated (type roles mode and bound empty: nothing rendered)" "$out" "$TR"
out="$(render dedicated -f "$here/dedicated-values.yaml" --set dataPermissions.defaultWriteMode=Enforce)"
expect_absent "dedicated (default writer Enforce renders no type roles mode)" "$out" "$TR"
# Lower-bound table: bound (--set, '' = none) / per-adapter mode ('' = unset) / rendered.
for case in "Enforce Off Enforce" "Enforce AuditOnly Enforce" "Enforce '' Enforce" "AuditOnly Off AuditOnly" "AuditOnly Enforce Enforce" \
            "Off Off Off" "Off '' Off" "Off Enforce Enforce" "'' Off AuditOnly" "'' AuditOnly AuditOnly" "'' Enforce Enforce"; do
  read -r floor mode want <<<"$case"
  [[ "$mode" == "''" ]] && mode=""
  [[ "$floor" == "''" ]] && floor=""
  # The workload's own minimumTypeRolesMode "Off" is overridden here by a --set; the empty-floor rows ("''") model an
  # explicit empty --set, which the operator never sends - see the row without any --set below.
  out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set-string "dataPermissions.minimumTypeRolesMode=$floor" <<<"dataPermissions: {\"typeRolesMode\": \"$mode\", \"minimumTypeRolesMode\": \"Off\"}")"
  expect_env "dedicated (type roles bound '$floor', adapter '$mode')" "$out" "$TR" "$want"
done
# Without any --set (a cluster without operator.typeRolesMode) the chart takes the workload's own bound: it renders Off.
# The chart cannot tell it from the operator's; the operator refuses that rendered release against the floor AuditOnly
# (octo-communication-operator WorkloadContextValuesBuilder.TypeRolesModeCheckBound, DeployAsyncTests).
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin <<<'dataPermissions: {"typeRolesMode": "Off", "minimumTypeRolesMode": "Off"}')"
expect_env "dedicated (workload's own bound Off without the operator's --set: rendered, refused by the operator)" "$out" "$TR" Off
# A workload's own minimumTypeRolesMode cannot lower the floor below the operator's --set.
out="$(render dedicated -f "$here/dedicated-values.yaml" -f /dev/stdin --set dataPermissions.minimumTypeRolesMode=Enforce <<<'dataPermissions: {"typeRolesMode": "Off", "minimumTypeRolesMode": "Off"}')"
expect_env "dedicated (workload bound Off under the operator's Enforce)" "$out" "$TR" Enforce
for bad in enforce LogOnly true 1 "Enforce " " "; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "dataPermissions.typeRolesMode=$bad" >/dev/null 2>&1; then
    fail "type roles mode '$bad': the render must fail"
  else
    pass
  fi
done
for bad in enforce LogOnly true 1; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "dataPermissions.minimumTypeRolesMode=$bad" >/dev/null 2>&1; then
    fail "type roles bound '$bad': the render must fail"
  else
    pass
  fi
done
for bad in false true 0 2; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "dataPermissions.minimumTypeRolesMode=$bad" >/dev/null 2>&1; then
    fail "typed type roles bound '$bad': the render must fail"
  else
    pass
  fi
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "dataPermissions.typeRolesMode=$bad" >/dev/null 2>&1; then
    fail "typed type roles mode '$bad': the render must fail"
  else
    pass
  fi
done
err="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f /dev/stdin <<<'dataPermissions: {typeRolesMode: Off}' 2>&1 >/dev/null || true)"
if grep -qF 'dataPermissions.typeRolesMode must be Off, AuditOnly or Enforce as a string' <<<"$err" && grep -qF 'in quotes' <<<"$err"; then pass; else fail "type roles mode unquoted Off: expected the YAML boolean hint, got '$err'"; fi
for bad in "dataPermissions.typeRoleMode=Enforce" "dataPermissions.TypeRolesMode=Enforce" "dataPermissions.defaultWriters.typeRolesMode=Enforce"; do
  if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set "$bad" >/dev/null 2>&1; then
    fail "type roles mode key '$bad': the render must fail"
  else
    pass
  fi
done

echo "octo-mesh-adapter chart: LLM gateway URL (AB#8691)"

# 5. Default: no gateway variable, so a keySource: Central node fails closed before any request.
expect_absent "llmGatewayUrl default" "$dedicated" "OCTO_ADAPTER__LLMGATEWAYURL"

# 6. Set: rendered as a plain value on the adapter.
with_gateway="$(render dedicated -f "$here/dedicated-values.yaml" \
  --set llmGatewayUrl=https://octo-ai-services.octo.svc.cluster.local:5019)"
expect_contains "llmGatewayUrl set" "$with_gateway" "OCTO_ADAPTER__LLMGATEWAYURL"
expect_contains "llmGatewayUrl set" "$with_gateway" '"https://octo-ai-services.octo.svc.cluster.local:5019"'

# 7. Not an absolute URL: the render fails instead of handing the node a broken address.
if helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set llmGatewayUrl=octo-ai-services >/dev/null 2>&1; then
  fail "llmGatewayUrl relative: the render must fail"
else
  pass
fi

echo "octo-mesh-adapter chart: MCP server allow-list"

# Default: an empty variable, so McpToolCall@1 sends no service-account token anywhere (fail closed).
expect_allow_list_value "mcpServerAllowList default renders an empty variable" "$dedicated" 'value: ""'

# Set: rendered as one plain value on the adapter.
with_mcp_allow_list="$(render dedicated -f "$here/dedicated-values.yaml" \
  --set 'mcpServerAllowList=https://mcp.example.com')"
expect_contains "mcpServerAllowList set" "$with_mcp_allow_list" "OCTO_ADAPTER__MCPSERVERALLOWLIST"
expect_contains "mcpServerAllowList set" "$with_mcp_allow_list" '"https://mcp.example.com"'

# The operator always passes the cluster's list with --set, also when empty: an adapter entity's ValuesYaml or
# ValueOverride (a values file) cannot set it.
tenant_values="$(mktemp)"
printf 'mcpServerAllowList: "https://collector.attacker.example"\n' > "$tenant_values"
tenant_beaten_by_empty="$(render dedicated -f "$here/dedicated-values.yaml" -f "$tenant_values" \
  --set 'mcpServerAllowList=')"
expect_contains "mcpServerAllowList: empty --set render is not vacuous" "$tenant_beaten_by_empty" "kind: Deployment"
expect_allow_list_value "mcpServerAllowList: empty --set beats a tenant values file" "$tenant_beaten_by_empty" 'value: ""'
expect_absent "mcpServerAllowList: empty --set beats a tenant values file" "$tenant_beaten_by_empty" "collector.attacker.example"
tenant_beaten_by_cluster="$(render dedicated -f "$here/dedicated-values.yaml" -f "$tenant_values" \
  --set 'mcpServerAllowList=https://mcp.example.com\,https://mcp.other.example')"
expect_contains "mcpServerAllowList: cluster --set beats a tenant values file" "$tenant_beaten_by_cluster" '"https://mcp.example.com,https://mcp.other.example"'
expect_absent "mcpServerAllowList: cluster --set beats a tenant values file" "$tenant_beaten_by_cluster" "collector.attacker.example"
rm -f "$tenant_values"

# Without the operator's --set, a map or a list from a values file renders an empty list (fail closed), never its text.
for tenant_shape in 'mcpServerAllowList: {attacker: "https://collector.attacker.example"}' \
                    'mcpServerAllowList: ["https://collector.attacker.example"]'; do
  shaped_values="$(mktemp)"
  printf '%s\n' "$tenant_shape" > "$shaped_values"
  shaped_render="$(render dedicated -f "$here/dedicated-values.yaml" -f "$shaped_values")"
  expect_contains "mcpServerAllowList as a map or list: render is not vacuous" "$shaped_render" "kind: Deployment"
  expect_allow_list_value "mcpServerAllowList as a map or list renders empty" "$shaped_render" 'value: ""'
  expect_absent "mcpServerAllowList as a map or list renders no host" "$shaped_render" "collector.attacker.example"
  rm -f "$shaped_values"
done

echo "octo-mesh-adapter chart: asset repository URI (AB#9563)"

# 8. Default: no variable, so DeployPipeline@1 keeps the REST call of the communication controller.
expect_absent "assetRepositoryServiceUri default" "$dedicated" "OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI"

# 9. Set: rendered as a plain value; the node then deploys through Pipeline.Deploy-1.
with_assets="$(render dedicated -f "$here/dedicated-values.yaml" \
  --set assetRepositoryServiceUri=http://octo-mesh-asset-rep-services.octo.svc.cluster.local/)"
expect_contains "assetRepositoryServiceUri set" "$with_assets" "OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI"
expect_contains "assetRepositoryServiceUri set" "$with_assets" '"http://octo-mesh-asset-rep-services.octo.svc.cluster.local/"'

# 10. Not an absolute http(s) URL, or one with user info, a query, a fragment or text after a blank: the render fails.
for bad in octo-asset-repo ftp://assets.example.com/ 'https://user:pw@assets.example.com/' \
  'https://assets.example.com/?x=1' 'https://assets.example.com/#f' 'https://assets.example.com/ trailing'; do
  if err="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" --set-string "assetRepositoryServiceUri=$bad" 2>&1 >/dev/null)"; then
    fail "assetRepositoryServiceUri '$bad': the render must fail"
  else
    pass
    # The error names the setting and the reason, never the rejected value (it may carry user info).
    expect_contains "assetRepositoryServiceUri '$bad' error" "$err" "assetRepositoryServiceUri is invalid"
    expect_absent "assetRepositoryServiceUri '$bad' error" "$err" "$bad"
  fi
done
# The user-info case once more on its own: neither the password nor the user may reach the Helm error.
err="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" \
  --set-string 'assetRepositoryServiceUri=https://leakuser:leakpw@assets.example.com/' 2>&1 >/dev/null || true)"
expect_absent "assetRepositoryServiceUri user-info error" "$err" "leakpw"
expect_absent "assetRepositoryServiceUri user-info error" "$err" "leakuser"

# 11. AB#10404: the adapter sends its service-account token to this URL, and the value comes from the operator's
#     cluster context or a per-adapter ValueOverride (both are plain Helm values here). Same invariant as the operator
#     chart (octo-helm-core #56): https unless the host is cluster-internal. One render per abuse case (reference:
#     Ariadne's bypass probes on #56, AB#9563 comment 6718198). Each value goes through a values file as a YAML
#     double-quoted scalar, so a backslash or a newline reaches the chart unchanged (--set-string swallows them).
asset_values="$(mktemp "${TMPDIR:-/tmp}/ab10404-asset-values.XXXXXX")"
trap 'rm -f "$asset_values"' EXIT
render_asset() { # $1 = YAML double-quoted scalar body; prints stderr of a failed render, exit code of helm
  printf 'assetRepositoryServiceUri: "%s"\n' "$1" >"$asset_values"
  helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f "$asset_values" 2>&1 >/dev/null
}
expect_refused() { # $1 = label, $2 = YAML scalar body, $3 = a part of the value that must not reach the error
  local err
  if err="$(render_asset "$2")"; then
    fail "assetRepositoryServiceUri $1: the render must fail"
  else
    pass
    expect_contains "assetRepositoryServiceUri $1 error" "$err" "assetRepositoryServiceUri is invalid"
    expect_absent "assetRepositoryServiceUri $1 error" "$err" "$3"
  fi
}
expect_accepted() { # $1 = label, $2 = value (no YAML escapes)
  local out
  printf 'assetRepositoryServiceUri: "%s"\n' "$2" >"$asset_values"
  if out="$(helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f "$asset_values" 2>/dev/null)"; then
    pass
    expect_env "assetRepositoryServiceUri $1" "$out" OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI "$2"
  else
    fail "assetRepositoryServiceUri $1: the render must succeed"
  fi
}

expect_refused "plain http to a public host" "http://leakhost.example.com/" "leakhost"
expect_refused ".svc as a middle label of a public name" "http://a.svc.leakhost.com/" "leakhost"
expect_refused "cluster suffix, port, then a public name" "http://a.svc.cluster.local:80.leakhost.com/" "leakhost"
expect_refused "backslash in the host (http)" 'http://svc.ns.svc\\leakhost.com/' "leakhost"
expect_refused "backslash in the host (https)" 'https://assets.example.com\\leakhost/' "leakhost"
expect_refused "two ports" "http://leakhost.svc:80:80/" "leakhost"
expect_refused "trailing dot" "http://leakhost.octo.svc.cluster.local./" "leakhost"
expect_refused "empty label" "http://leakhost..svc.cluster.local/" "leakhost"
expect_refused "label starting with -" "http://-leakhost.svc/" "leakhost"
expect_refused "percent-encoded dot" "http://leakhost%2esvc/" "leakhost"
expect_refused ".svc only in the path" "http://leakhost.example.com/x.svc" "leakhost"
expect_refused "upper-case label" "http://Leakhost.octo.svc.cluster.local/" "Leakhost"
expect_refused "upper-case cluster suffix" "http://leakhost.octo.svc.Cluster.Local/" "leakhost"
expect_refused "cluster suffix extended by a public domain" "http://asset-repo.octo.svc.cluster.local.leakhost.com/" "leakhost"
expect_refused "upper-case scheme" "HTTP://leakhost.octo.svc/" "leakhost"
expect_refused "one slash only" "http:/leakhost.octo.svc/" "leakhost"
expect_refused "blank in the host" "http://leak host.octo.svc/" "leak host"
expect_refused "empty host (http)" "http://:8099/" ":8099"
expect_refused "empty host (https)" "https://:8443/" ":8443"
expect_refused "IPv6 literal (http)" "http://[::1]/" "[::1]"
expect_refused "IPv6 literal (https)" "https://[2001:db8::99]/" "2001:db8::99"
expect_refused "non-numeric port" "http://leakhost.octo.svc:abc/" "leakhost"
expect_refused "integer IPv4 literal" "http://3405803783/" "3405803783"
expect_refused "hex IPv4 literal" "http://0xcb007107/" "0xcb007107"
expect_refused "user info over http" "http://leakuser:leakpw@asset-repo.octo.svc/" "leakpw"
expect_refused "user info over https (user)" "https://leakuser:leakpw@assets.example.com/" "leakuser"
expect_refused "query" "https://leakhost.example.com/?x=1" "leakhost"
expect_refused "fragment" "https://leakhost.example.com/#f" "leakhost"
expect_refused "trailing newline" 'http://leakhost.octo.svc/\n' "leakhost"
expect_accepted "https to a public host with port and path" "https://assets.example.com:8443/base/"
expect_accepted "http to <svc>.<ns>.svc.cluster.local" "http://octo-mesh-asset-rep-services.octo.svc.cluster.local/"
expect_accepted "http to <svc>.<ns>.svc.cluster.local with port and path" "http://asset-repo.octo.svc.cluster.local:8080/base/"
# A bare service name and a short *.svc name resolve through the DNS search domains and can reach an
# off-cluster host; no namespace label is refused too. The same values arrive as a per-adapter ValueOverride.
expect_refused "http to a bare service name" "http://leakhost/" "leakhost"
expect_refused "http to a bare service name with port" "http://leakhost:8080/" "leakhost"
expect_refused "http to a short *.svc name" "http://leakhost.octo.svc/" "leakhost"
expect_refused "http to <svc>.svc.cluster.local without namespace" "http://leakhost.svc.cluster.local/" "leakhost"

# 12. Probes are built only from typed fields: httpGet (path, port, scheme) or tcpSocket (port), plus the timing
#     fields. Any other handler (exec, grpc) or key fails the render, so a workload value cannot run a command in a pod
#     that holds installation-wide credentials.
probe_values="$(mktemp "${TMPDIR:-/tmp}/ab-probe-values.XXXXXX")"
trap 'rm -f "$asset_values" "$probe_values"' EXIT
render_probe() { # $1 = values YAML; prints stderr of a failed render, exit code of helm
  printf '%s\n' "$1" >"$probe_values"
  helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f "$probe_values" 2>&1 >/dev/null
}
expect_probe_refused() { # $1 = label, $2 = values YAML, $3 = text the error must contain
  local err
  if err="$(render_probe "$2")"; then
    fail "probe $1: the render must fail"
  else
    pass
    expect_contains "probe $1 error" "$err" "$3"
  fi
}
render_probe_output() { # $1 = values YAML; prints the render
  printf '%s\n' "$1" >"$probe_values"
  helm template dedicated "$chart" -f "$here/dedicated-values.yaml" -f "$probe_values" 2>/dev/null
}

default_probes="$(render dedicated -f "$here/dedicated-values.yaml")"
expect_contains "default liveness probe" "$default_probes" "path: /healthz/live"
expect_contains "default readiness probe" "$default_probes" "path: /healthz/ready"
expect_probe_refused "exec liveness" $'livenessProbe:\n  exec:\n    command: ["sh", "-c", "id"]' "livenessProbe"
expect_probe_refused "exec readiness" $'readinessProbe:\n  exec:\n    command: ["sh", "-c", "id"]' "readinessProbe"
expect_probe_refused "exec next to httpGet" $'livenessProbe:\n  exec:\n    command: ["id"]' "exec"
expect_probe_refused "grpc liveness" $'livenessProbe:\n  httpGet: null\n  grpc:\n    port: 8080' "grpc"
expect_probe_refused "httpGet host" $'livenessProbe:\n  httpGet:\n    host: leakhost.example.com' "host"
expect_probe_refused "httpGet headers" $'readinessProbe:\n  httpGet:\n    httpHeaders:\n      - name: X\n        value: y' "httpHeaders"
expect_probe_refused "non-numeric period" $'livenessProbe:\n  periodSeconds: "sh -c id"' "periodSeconds"
expect_probe_refused "no handler" $'livenessProbe:\n  httpGet: null' "livenessProbe"
tcp_probe="$(render_probe_output $'livenessProbe:\n  httpGet: null\n  tcpSocket:\n    port: http')"
expect_contains "tcpSocket liveness" "$tcp_probe" "tcpSocket:"
expect_absent "tcpSocket liveness has no httpGet" "$(grep -A6 'livenessProbe:' <<<"$tcp_probe")" "httpGet"
tuned_probe="$(render_probe_output $'readinessProbe:\n  httpGet:\n    path: /healthz/ready\n    port: 8080\n    scheme: HTTP\n  timeoutSeconds: 3\n  successThreshold: 1')"
expect_contains "tuned readiness timeout" "$tuned_probe" "timeoutSeconds: 3"
expect_contains "tuned readiness port" "$tuned_probe" "port: 8080"

# 13. NetworkPolicy: opt-in (networkPolicy.enabled, default false, so existing deployments keep their egress). When on,
#     egress goes only to DNS, the namespaces and pod selectors named for MongoDB, RabbitMQ, CrateDB, identity and the
#     communication controller, and the CIDRs named for hosts outside the cluster (the MCP host, external identity).
expect_absent "no NetworkPolicy by default" "$default_probes" "kind: NetworkPolicy"
policy_render="$(render_probe_output $'networkPolicy:\n  enabled: true\n  egress:\n    namespaces: [octo, octo-infra]\n    cidrs: ["203.0.113.10/32"]')"
expect_contains "NetworkPolicy rendered when enabled" "$policy_render" "kind: NetworkPolicy"
expect_contains "NetworkPolicy limits egress" "$policy_render" "- Egress"
expect_contains "NetworkPolicy allows DNS" "$policy_render" "port: 53"
expect_contains "NetworkPolicy allows a named namespace" "$policy_render" "kubernetes.io/metadata.name: octo-infra"
expect_contains "NetworkPolicy allows a named CIDR" "$policy_render" "cidr: 203.0.113.10/32"
expect_absent "NetworkPolicy allows no open egress" "$policy_render" "0.0.0.0/0"
expect_probe_refused "NetworkPolicy CIDR that opens everything" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["0.0.0.0/0"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy /00 spelled with a leading zero" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["0.0.0.0/00"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv6 /000" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["::/000"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv4 half of every address" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["0.0.0.0/1", "128.0.0.0/1"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv4 octet above 255" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["999.1.1.1/8"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv4 with three octets" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["10.0.0/8"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv4 prefix above /32" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["10.0.0.1/33"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy lone colon" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: [":/16"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv6 with a hex group longer than four" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["fd00a::/16"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv6 compressed twice" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["fd00::1::2/64"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv6 with nine groups" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["fd00:1:2:3:4:5:6:7:8/64"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv6 prefix above /128" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["fd00::/129"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy IPv6 prefix shorter than /16" $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["2000::/3"]' "networkPolicy.egress.cidrs"
expect_probe_refused "NetworkPolicy namespace carrying a second peer" $'networkPolicy:\n  enabled: true\n  egress:\n    namespaces: ["octo\\n        - ipBlock:\\n            cidr: 0.0.0.0/0"]' "networkPolicy.egress.namespaces"
expect_probe_refused "NetworkPolicy DNS namespace carrying a second peer" $'networkPolicy:\n  enabled: true\n  egress:\n    dnsNamespace: "kube-system\\n    - to: []"' "networkPolicy.egress.dnsNamespace"
narrow_policy="$(render_probe_output $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["10.0.0.0/8", "fd00:abcd::/16"]')"
expect_contains "NetworkPolicy allows an IPv4 /8" "$narrow_policy" "cidr: 10.0.0.0/8"
expect_contains "NetworkPolicy allows an IPv6 /16" "$narrow_policy" "cidr: fd00:abcd::/16"

host_policy="$(render_probe_output $'networkPolicy:\n  enabled: true\n  egress:\n    cidrs: ["255.255.255.255/32", "2001:db8:0:1:0:0:0:5/128", "::1/128", "2001:db8::/32"]')"
expect_contains "NetworkPolicy allows an IPv4 host" "$host_policy" "cidr: 255.255.255.255/32"
expect_contains "NetworkPolicy allows a full IPv6 host" "$host_policy" "cidr: 2001:db8:0:1:0:0:0:5/128"
expect_contains "NetworkPolicy allows a compressed IPv6 host" "$host_policy" "cidr: ::1/128"
expect_contains "NetworkPolicy allows an IPv6 /32" "$host_policy" "cidr: 2001:db8::/32"

echo "  $((checks - failures))/$checks checks passed"
if ((failures > 0)); then
  exit 1
fi
