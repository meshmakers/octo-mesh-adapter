{{/*
  Kubernetes EnvVar.value is typed string, so every env value must render as a
  YAML string scalar. Without `| quote`, values that look like YAML scalars of
  another type (numbers, booleans, "null", "yes/no") get interpreted as that
  type and the apiserver rejects the Deployment with
  "cannot unmarshal number into Go struct field EnvVar.value of type string".
  Specifically: blueprint-seeded RtIds like 670000000000000000000002 are 24
  decimal digits and parse as numbers. `| quote` everywhere — env values are
  always strings.
*/}}
{{- define "octo-mesh.system-env" -}}
- name: OCTO_SYSTEM__DATABASEHOST
  value: {{ .Values.clusterDependencies.mongodbHost | quote }}
{{- if .Values.clusterDependencies.systemDatabaseName }}
{{/*
  Instance isolation (Epic AB#4944): the tenant registry lives in this database, and
  the adapter resolves its own tenant through it on every CK-model load. It must match
  the core services' serviceDefaults.systemDatabaseName; an instance on a non-default
  system database otherwise fails with "Tenant '<id>' does not exist". Omitted when
  unset, so a single-instance cluster keeps the adapter's compiled-in default.
*/}}
- name: OCTO_SYSTEM__SYSTEMDATABASENAME
  value: {{ .Values.clusterDependencies.systemDatabaseName | quote }}
{{- end }}
{{- if .Values.clusterDependencies.tenantDatabasePrefix }}
{{/*
  AB#8797 / Epic AB#4944: the instance's MongoDB tenant-database prefix, projected by the
  communication operator. Must match the core services' clusterDependencies.tenantDatabasePrefix.
  Omitted when unset, so tenant database names stay as before.
*/}}
- name: OCTO_SYSTEM__TENANTDATABASEPREFIX
  value: {{ .Values.clusterDependencies.tenantDatabasePrefix | quote }}
{{- end }}
{{- if .Values.clusterDependencies.mongodbReplicaSet }}
- name: OCTO_SYSTEM__REPLICASETNAME
  value: {{ .Values.clusterDependencies.mongodbReplicaSet | quote }}
{{- end }}
{{/*
  🔴 AB#4924 — a pool member gets NEITHER of these, and could not be deployed if it did.

  They are the installation's shared datasource and admin passwords: the datasource user name is a
  format string over the database name, so whoever holds that password can open EVERY tenant's
  database, and the admin password needs no explanation. A pool member executes work for tenants
  other than the one that owns it and is handed exactly one of them at a time by a lease — a standing
  credential to all of them would make that lease decorative. The communication operator refuses to
  hand the cluster-secret tier to an AdapterPool for the same reason (WorkloadReconciler
  .AppendClusterSecrets), so the values would not arrive anyway and `octo-mesh.secretEnv`, which fails
  on an empty value, would fail the render instead.

  What replaces them: the member is TOLD where the leased tenant lives and how to open it
  (ITenantLocationSource + ITenantDatabaseCredentialSource in the runtime engine, both fed from the
  lease), so it never resolves a tenant through the installation's registry and never needs an
  installation-wide credential at all. The host, the system database name and the replica set above
  are not secrets and are still rendered — a connection needs an address either way.
*/}}
{{- if not (include "octo-mesh.isPoolMember" .) }}
{{ include "octo-mesh.secretEnv" (dict "envName" "OCTO_SYSTEM__DATABASEUSERPASSWORD" "value" .Values.secrets.databaseUser "legacyKey" "databaseUser" "context" .) }}
{{ include "octo-mesh.secretEnv" (dict "envName" "OCTO_SYSTEM__ADMINUSERPASSWORD" "value" .Values.secrets.databaseAdmin "legacyKey" "databaseAdmin" "context" .) }}
{{- include "octo-mesh.secretEncryption-env" . }}
{{- end }}
{{- end }}

{{/*
  AB#5536 — SECRET attribute key ring (concept AB#5528 §3.5), bound by the engine as
  SecretEncryption:Keys:<kid> / :ActiveKeyId / :LegacyV1Key. The communication operator
  supplies it as secrets.secretEncryption.* for workloads with ReceivesClusterSecrets=true
  (keys + legacy key as valueFrom maps into {release}-octo-secrets, the active key id as a
  plain string). Rendered only when provided: an adapter without the ring still starts,
  and only writing or reading a SECRET attribute fails with a configuration error.
  The key id keeps its case in the variable name — it is the id the engine writes into
  the enc:v2:<kid>: header.
*/}}
{{- define "octo-mesh.secretEncryption-env" -}}
{{- $se := .Values.secrets.secretEncryption | default dict }}
{{- $keys := $se.keys | default dict }}
{{- range $kid, $value := $keys }}
{{- if not (regexMatch "^[a-z0-9]{1,32}$" $kid) }}
{{- fail (printf "secrets.secretEncryption.keys: key id '%s' must be 1-32 lowercase letters or digits" $kid) }}
{{- end }}
{{ include "octo-mesh.secretEnv" (dict "envName" (printf "OCTO_SECRETENCRYPTION__KEYS__%s" $kid) "value" $value "legacyKey" (printf "secretEncryptionKey-%s" $kid) "context" $) }}
{{- end }}
{{- if $keys }}
{{- $active := $se.activeKeyId | default "" }}
{{- if and (not $active) (eq (len $keys) 1) }}
{{- $active = keys $keys | first }}
{{- end }}
{{- if not (hasKey $keys $active) }}
{{- fail (printf "secrets.secretEncryption.activeKeyId '%s' is not a key id of secrets.secretEncryption.keys (%s)" $active (keys $keys | sortAlpha | join ", ")) }}
{{- end }}
- name: OCTO_SECRETENCRYPTION__ACTIVEKEYID
  value: {{ $active | quote }}
{{- end }}
{{- if $se.legacyV1Key }}
{{ include "octo-mesh.secretEnv" (dict "envName" "OCTO_SECRETENCRYPTION__LEGACYV1KEY" "value" $se.legacyV1Key "legacyKey" "secretEncryptionLegacyV1Key" "context" $) }}
{{- end }}
{{- end }}

{{- define "octo-mesh.broker-env" -}}
- name: {{ printf "%s__BROKERHOST" (upper .name) }}
  value: {{ .global.Values.clusterDependencies.rabbitMqHost | quote }}
- name: {{ printf "%s__BROKERUSERNAME" (upper .name) }}
  value: {{ .global.Values.clusterDependencies.rabbitMqUser | quote }}
{{ include "octo-mesh.secretEnv" (dict "envName" (printf "%s__BROKERPASSWORD" (upper .name)) "value" .global.Values.secrets.rabbitmq "legacyKey" "rabbitmq" "context" .global) }}
{{- end }}

{{- define "octo-mesh.streamdata-env" -}}
# Instance-level kill switch for StreamData. Read by
# StreamDataInstanceConfiguration (root "StreamData" config section, hence
# the fixed env-var name without a service prefix). Defaults to false so
# the feature is opt-in per cluster.
- name: OCTO_STREAMDATA__ENABLED
  value: {{ .global.Values.clusterDependencies.streamDataEnabled | quote }}
{{- if .global.Values.clusterDependencies.streamDataSchemaInstancePrefix }}
{{/*
  AB#4946 / Epic AB#4944: prefixes the tenant's CrateDB schema so a second instance
  does not read and write the first one's data. Same root "StreamData" config section
  as the kill switch above, hence no service prefix. Omitted when unset — the legacy,
  unprefixed schema names stay byte-identical.
*/}}
- name: OCTO_STREAMDATA__SCHEMAINSTANCEPREFIX
  value: {{ .global.Values.clusterDependencies.streamDataSchemaInstancePrefix | quote }}
{{- end }}
- name: {{ printf "%s__STREAMDATAHOST" (upper .name) }}
  value: {{ .global.Values.clusterDependencies.streamDataHost | quote }}
- name: {{ printf "%s__STREAMDATAUSER" (upper .name) }}
  value: {{ .global.Values.clusterDependencies.streamDataUser | quote }}
{{/*
  🔴 AB#4924 — withheld from a pool member, like the two Mongo secrets above, and for
  a reason that cannot be fixed by handing it over: there is NO per-tenant CrateDB
  principal. The engine holds one connection string per installation and separates
  tenants by SCHEMA, so this one credential reaches every tenant's stream data. On a
  lease it would be time-scoped but not tenant-scoped — the shape of the mechanism
  without its substance.

  The accepted consequence (concept §4, AB#4924): a LEASED pipeline that writes an
  archive fails to connect, rather than reaching a neighbour's schema. A per-tenant
  CrateDB principal has to exist before that can change.

  The host and user above are not secrets and stay rendered, so the failure is a
  refused connection with a named user rather than a half-configured process.
*/}}
{{- if not (include "octo-mesh.isPoolMember" .global) }}
{{ include "octo-mesh.secretEnv" (dict "envName" (printf "%s__STREAMDATAPASSWORD" (upper .name)) "value" .global.Values.secrets.streamDataPassword "legacyKey" "streamDataPassword" "context" .global) }}
{{- end }}
{{- end }}


{{/*
  The node read guard mode an adapter runs (OCTO_RUNTIMEREADGUARD__MODE): the higher of
  runtimeReadGuard.mode (unset, null or "" = Warn, the engine default) and the lower bound runtimeReadGuard.minimumMode
  (unset, null or "" = no bound), in the order Off < Warn < Enforce. The communication operator projects the cluster's
  mode as runtimeReadGuard.mode (lowest layer) and passes it as the bound with --set, so neither the
  workload's values nor a ValueOverride can lower it. Both accept Off, Warn or Enforce in any letter case (the engine
  binds the enum case-insensitively) and render the canonical spelling; an unquoted Off/On in a values file is the
  YAML 1.1 boolean false/true and renders as Off/Warn. Anything else fails the render: the engine would run an unknown
  mode as Warn, which would silently undercut an Enforce bound.
  Argument: the runtimeReadGuard map. Output: Off, Warn or Enforce.
*/}}
{{- define "octo-mesh.runtimeReadGuardMode" -}}
{{- $readGuard := . }}
{{- $canonical := dict "off" "Off" "warn" "Warn" "enforce" "Enforce" }}
{{- $rank := dict "Off" 0 "Warn" 1 "Enforce" 2 }}
{{- $mode := $readGuard.mode }}
{{- if kindIs "bool" $mode }}{{- $mode = ternary "Warn" "Off" $mode }}{{- end }}
{{- if or (kindIs "invalid" $mode) (and (kindIs "string" $mode) (eq (trim $mode) "")) }}{{- $mode = "Warn" }}{{- end }}
{{- if not (and (kindIs "string" $mode) (hasKey $canonical (lower (trim $mode)))) }}
{{- fail (printf "runtimeReadGuard.mode must be Off, Warn or Enforce, got '%v'" $mode) }}
{{- end }}
{{- $mode = get $canonical (lower (trim $mode)) }}
{{- $bound := $readGuard.minimumMode }}
{{- if kindIs "bool" $bound }}{{- $bound = ternary "Warn" "Off" $bound }}{{- end }}
{{- if not (or (kindIs "invalid" $bound) (and (kindIs "string" $bound) (eq (trim $bound) ""))) }}
{{- if not (and (kindIs "string" $bound) (hasKey $canonical (lower (trim $bound)))) }}
{{- fail (printf "runtimeReadGuard.minimumMode must be Off, Warn or Enforce, got '%v' (the communication operator sets it)" $bound) }}
{{- end }}
{{- $bound = get $canonical (lower (trim $bound)) }}
{{- if lt (get $rank $mode) (get $rank $bound) }}{{- $mode = $bound }}{{- end }}
{{- end }}
{{- $mode }}
{{- end }}
{{- /*
  A runtime read guard number (maxTake, defaultTake, maxResultTake) as the engine binds it: a whole number
  from 1 to 2147483647 (Int32). Anything else fails the render: a fractional value (250.5) would be cut by int64, a
  value above Int32 would make the engine's binding of the whole section fail (in Enforce the node reads then fail
  closed, see octo-construction-kit-engine-mongodb docs/runtime-read-guard.md). Helm reads the numbers of a values file
  as float64 (1000000 would render as 1e+06), so the result is rendered as an integer.
  Argument: list key value. Output: the integer.
*/}}
{{- define "octo-mesh.runtimeReadGuardNumber" -}}
{{- $key := index . 0 }}
{{- $value := index . 1 }}
{{- $message := printf "runtimeReadGuard.%s must be a whole number from 1 to 2147483647, got '%v'" $key $value }}
{{- if or (kindIs "bool" $value) (kindIs "map" $value) (kindIs "slice" $value) (and (kindIs "string" $value) (not (regexMatch "^[1-9][0-9]*$" $value))) }}
{{- fail $message }}
{{- end }}
{{- if and (or (kindIs "float64" $value) (kindIs "float32" $value)) (ne (float64 $value) (floor $value)) }}
{{- fail $message }}
{{- end }}
{{- if or (lt (float64 $value) 1.0) (gt (float64 $value) 2147483647.0) }}
{{- fail $message }}
{{- end }}
{{- $value | int64 }}
{{- end }}
{{- define "octo-mesh.env" -}}
- name: ASPNETCORE_URLS
  value: "http://+:80"
{{- /*
  AB#5478 §2.1 + §2.2 — per-tenant identity for this workload.

  Both halves of the identity were collapsed across tenants before this. The pod
  label app.kubernetes.io/name is the CHART name, identical for every adapter of
  every tenant in the cluster, and the in-process SDK fell back to the entry
  assembly name, equally shared. So every tenant's adapter arrived in Dash0 as a
  single service — measured on test-2: 127,976 requests at p95 3.19 s with no way
  to tell whose latency that was.

  OTEL_SERVICE_NAME is the release name, which under the operator already reads
  {tenantId}-{workloadName} and is already the value of the
  app.kubernetes.io/service label. Metrics, traces and logs therefore land on the
  SAME name: metrics and traces because container env beats everything the operator
  would otherwise derive, logs because the Dash0Monitoring transform reads that
  label. One value, three signals.

  octo.tenant.id carries the tenant as its own dimension on every span, metric and
  log record of this pod, with no code change. One spelling fleet-wide — the
  engine's own `tenant` / `streamdata.tenant` attributes are being unified onto
  this key, so do not introduce a fourth.

  Guarded on tenantId because the chart defaults it to "" for out-of-band installs;
  an empty value would publish `octo.tenant.id=` as a real, wrong attribute.
*/}}
- name: OTEL_SERVICE_NAME
  value: {{ include "octo-mesh.service-fullname" . | quote }}
{{- if .Values.tenantId }}
- name: OTEL_RESOURCE_ATTRIBUTES
  value: {{ printf "octo.tenant.id=%s" .Values.tenantId | quote }}
{{- end }}
# Our own ActivitySources, declared to the injected .NET auto-instrumentation.
# The adapter hosts the same StreamData engine as the platform services, so the
# same two sources are emitted here — and the same rule applies: the SDK inside
# the process subscribes to them (Meshmakers.Octo.Services.Observability) but
# deliberately carries no trace exporter in the cluster, because a second one
# would duplicate every HTTP span the injector already sends. Naming them here
# is what gets these spans out. Mirrors the identical block in the octo-mesh
# chart; keep the two lists in step.
- name: OTEL_DOTNET_AUTO_TRACES_ADDITIONAL_SOURCES
  value: "Meshmakers.Octo.StreamData,Meshmakers.Octo.StreamData.Crate,Meshmakers.Octo.DistributionEventHub,Wolverine"
{{- /*
  AB#5478 section 2.3: the level comes from the environment now, not from a
  hard-coded minlevel="Debug" in the adapter repository. Omitted unless set, and
  nlog.config then falls back to Info.
*/}}
{{- if .Values.logLevel }}
- name: OCTO_LOG_LEVEL
  value: {{ .Values.logLevel | quote }}
{{- end }}
{{- if .Values.logLevelRoot }}
- name: OCTO_LOG_LEVEL_ROOT
  value: {{ .Values.logLevelRoot | quote }}
{{- end }}
{{- $name := "OCTO_ADAPTER" }}
{{ include "octo-mesh.system-env" . }}
{{ include "octo-mesh.broker-env" (dict "global" . "name" $name) }}
{{ include "octo-mesh.streamdata-env" (dict "global" . "name" $name) }}
- name: OCTO_ADAPTER__INSTANCEPREFIX
  value: {{ .Values.instancePrefix | quote }}
{{/*
  AB#4924 — a pool member is a different kind of process, and the difference is
  visible right here.

  `IsEnabled` on AdapterPoolMemberOptions requires BOTH ids, so both are the
  condition; half a configuration must render as "not a pool member" rather than
  as a broken one. A member then gets neither a dedicated tenant nor an adapter
  RtId: it belongs to no tenant until a lease arrives, and it registers through
  the pool hub rather than as an adapter entity. The SDK clears
  AdapterOptions.DedicatedTenantId on a configured member regardless
  (ConfigurePoolMemberAdapterTenantId), because three call sites justify their
  safety with that value being null — but a chart that still rendered a tenant
  would make `kubectl describe pod` say the opposite of what the process does.

  No MEMBERID: AdapterPoolMemberOptions.EffectiveMemberId falls back to the
  machine name, which is the pod name here. A configured value would give every
  replica of the deployment the same member id, and the controller's registry
  keys members by it.
*/}}
{{- $isPoolMember := include "octo-mesh.isPoolMember" . }}
{{- if $isPoolMember }}
{{/*
  🔴 The ENV names must spell AdapterPoolTenantId / AdapterPoolRtId, the VALUES keys must not.
  They are two different contracts and they were renamed apart (AB#4924).

  The env names bind `AdapterPoolMemberOptions` in octo-communication-sdk: section "AdapterPool"
  plus properties `AdapterPoolTenantId` / `AdapterPoolRtId`, so the keys are
  OCTO_ADAPTERPOOL__ADAPTERPOOLTENANTID / __ADAPTERPOOLRTID. Stuttery, and not ours to shorten.
  Emitting the old POOLTENANTID / POOLRTID binds nothing, `IsEnabled` reads false, and the process
  starts as an ORDINARY ADAPTER with no tenant and no rtId — running, healthy, 1/1 Ready, and not a
  pool member. Observed on a local kind cluster.

  The values keys stay `adapterPool.poolTenantId` / `.poolRtId`: the `adapterPool.` prefix already
  says which pool, and the communication controller writes exactly those two paths
  (DeploymentSiteService.AppendAdapterPoolMemberOverrides). Renaming them here breaks that instead.
*/}}
- name: OCTO_ADAPTERPOOL__ADAPTERPOOLTENANTID
  value: {{ .Values.adapterPool.poolTenantId | quote }}
- name: OCTO_ADAPTERPOOL__ADAPTERPOOLRTID
  value: {{ .Values.adapterPool.poolRtId | quote }}
{{- else }}
{{/*
  AB#4924 increment 3 renamed this: the property behind OCTO_ADAPTER__TENANTID was
  DELETED, and the key only still works because ConfigureLegacyAdapterTenantId binds
  it for one deprecation release — at the price of a warning in this adapter's log on
  every start, naming this chart as the thing to fix. DEDICATEDTENANTID is the name
  that says what it is: the single tenant a dedicated adapter is pinned to, used for
  its hub route and its own credential and for nothing on the execution path.
*/}}
- name: OCTO_ADAPTER__DEDICATEDTENANTID
  value: {{ .Values.tenantId | quote }}
- name: OCTO_ADAPTER__ADAPTERRTID
  value: {{ .Values.adapterRtId | quote }}
{{- end }}
- name: OCTO_ADAPTER__COMMUNICATIONCONTROLLERSERVICESURI
  value: {{ .Values.communicationControllerServiceUri | quote }}
{{- if .Values.ignoreCertificateValidation }}
{{/*
  🔴 AB#5303 items 1+2. Rendered ONLY when set, and never `false`: an absent variable and a
  false one mean the same thing to the SDK, and the absent one cannot be mistaken for a
  deliberate choice in `kubectl describe pod`.

  Until AB#5303 this variable had no route into the container at all, and the one place that
  read it set ServicePointManager, which SocketsHttpHandler ignores. It now turns off TLS
  certificate validation for every outgoing Octo call of the process — and the SDK refuses it
  when ASPNETCORE_ENVIRONMENT says Production. Development and private-PKI clusters only; the
  supported answer for the latter is a trusted CA in the image (AB#5303 item 3), not this.
*/}}
- name: OCTO_ADAPTER__IGNORECERTIFICATEVALIDATION
  value: "true"
{{- end }}
- name: OCTO_ADAPTER__ADAPTERCKTYPEID
  value: "System.Communication/Adapter"
- name: OCTO_ADAPTER__REPORTINGSERVICEURL
  value: {{ .Values.reportingServiceUri | quote }}
{{/*
  AB#9563 - base URI of the asset repository (AdapterOptions.AssetRepositoryServicesUri). Rendered only
  when set: without it DeployPipeline@1 keeps the REST call of the communication controller; with it the
  node deploys through the CK method Pipeline.Deploy-1. The switch is per adapter, no global flag.
  AB#10404 - the adapter sends its service-account token to this URL, and the value reaches the chart both from
  the operator's cluster context and from a per-adapter ValueOverride (Path assetRepositoryServiceUri), so the
  chart enforces the same invariant as the operator chart (octo-helm-core #56), the operator and the adapter:
  https unless the host is cluster-internal (<service>.<namespace>(.<label>)*.svc.cluster.local; lower-case DNS
  labels, the first starting with a letter). A bare service name and a short *.svc name are refused, they go
  through the DNS search domains and can resolve off-cluster.
  Residual risk the URL cannot close: every name with fewer than ndots (5) dots,
  <service>.<namespace>.svc.cluster.local included, is first tried with the search domains of the pod and the
  node, also for an existing Service, so a search domain with a wildcard record can answer before the cluster
  DNS; an ExternalName Service under that name points at an external host. Prefer https; a cluster domain other
  than cluster.local needs https.
  The authority is a host of
  [A-Za-z0-9.-] plus an optional numeric port, so user info, a backslash, a blank, an empty host and an IPv6
  literal fail for https too; the scheme is lower case. The error messages never print the value.
*/}}
{{- with .Values.assetRepositoryServiceUri }}
{{- $assetRepoUri := toString . }}
{{- if not (regexMatch "^https?://[A-Za-z0-9]([-A-Za-z0-9.]*[A-Za-z0-9])?(:[0-9]{1,5})?(/[^\\s?#]*)?$" $assetRepoUri) }}
{{- fail "assetRepositoryServiceUri is invalid: it must be an absolute http(s) URL whose host has only letters, digits, '.' and '-' with an optional numeric port, without user info, query, fragment or blanks (the value is not printed, it may carry credentials)" }}
{{- end }}
{{- if hasPrefix "http://" $assetRepoUri }}
{{- $assetRepoHost := regexReplaceAll ":[0-9]+$" (regexReplaceAll "^http://([^/]+).*$" $assetRepoUri "${1}") "" }}
{{- if not (regexMatch "^[a-z]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)+\\.svc\\.cluster\\.local$" $assetRepoHost) }}
{{- fail "assetRepositoryServiceUri is invalid: it must use https unless the host is cluster-internal (<service>.<namespace>.svc.cluster.local), because the adapter sends its service-account token there (the value is not printed)" }}
{{- end }}
{{- end }}
- name: OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI
  value: {{ . | quote }}
{{- end }}
{{/*
  AB#8691 — base URL of the AI service's central-key LLM gateway
  (MeshAdapterConfiguration.LlmGatewayUrl). AnthropicAiQuery@1 with keySource: Central
  posts to {url}/llm/anthropic/v1/messages with the pipeline service account's token.
  Rendered only when set: without it a node that asks for the central key fails before
  any request (fail closed), and the tenant-key path is unaffected.
*/}}
{{- with .Values.llmGatewayUrl }}
{{- if not (regexMatch "^https?://[^/[:space:]]+" .) }}
{{- fail (printf "llmGatewayUrl must be an absolute http(s) URL, got '%s'" .) }}
{{- end }}
- name: OCTO_ADAPTER__LLMGATEWAYURL
  value: {{ . | quote }}
{{- end }}
{{/*
  The MCP servers McpToolCall@1, LlmQuery@1 and AnthropicAiQuery@1 may send a
  service-account or delegated caller token to
  (MeshAdapterConfiguration.McpServerAllowList): base URLs separated by comma,
  semicolon or space, e.g. the installation's MCP service. Always rendered, empty
  included, because the adapter reads the list only from this variable; a value
  that is not a string renders empty: no node sends such a token anywhere (fail closed).
*/}}
- name: OCTO_ADAPTER__MCPSERVERALLOWLIST
  value: {{ ternary .Values.mcpServerAllowList "" (kindIs "string" .Values.mcpServerAllowList) | quote }}
{{/*
  AB#5628 — tenant check for client-credentials tokens. Always rendered: an
  empty value would bind as the enum's zero value, which is Enforce as well,
  but the explicit value makes the mode readable in `kubectl describe pod`.
*/}}
- name: OCTO_ADAPTER__SERVICETOKENENFORCEMENT
  value: {{ .Values.serviceTokenEnforcement | default "Enforce" | quote }}
{{/*
  AB#9824 — runtime read guard of the pipeline nodes: Warn logs and counts unbounded
  runtime-entity reads (no take or take above maxTake), Off does nothing. Without the caps
  of AB#8911 (below) it never changes a read; Enforce (AB#8911) limits or refuses a node read
  above its limit. Always rendered so the mode is readable in `kubectl describe pod`.
  The communication operator passes the cluster's mode as the lower bound runtimeReadGuard.minimumMode
  with --set, which no values file overrides; the adapter runs the higher of mode and bound
  (octo-mesh.runtimeReadGuardMode), so a per-adapter ValueOverride may raise the mode, never lower it.
*/}}
{{- $readGuard := .Values.runtimeReadGuard | default dict }}
- name: OCTO_RUNTIMEREADGUARD__MODE
  value: {{ include "octo-mesh.runtimeReadGuardMode" $readGuard | quote }}
{{- /* A missing or null maxTake is the default 1000. Anything that is not a whole number from 1 to 2147483647 fails
  the render (octo-mesh.runtimeReadGuardNumber): int64 would turn 'abc' or 0 into 0, and with MaxTake 0 every read
  counts as unbounded. */}}
{{- $readGuardMaxTake := 1000 }}
{{- if and (hasKey $readGuard "maxTake") (not (kindIs "invalid" $readGuard.maxTake)) }}
{{- $readGuardMaxTake = $readGuard.maxTake }}
{{- end }}
- name: OCTO_RUNTIMEREADGUARD__MAXTAKE
  value: {{ include "octo-mesh.runtimeReadGuardNumber" (list "maxTake" $readGuardMaxTake) | quote }}
{{- /*
  AB#8911, AB#11347 - the limits of the node reads (GetRtEntitiesByType@1, GetQueryById@1, GetAssociationTargets@1; not
  GetRtEntitiesByWellKnownName@1): defaultTake (most entities of a read without take) and maxResultTake (largest take of
  a node read). Warn only judges, Enforce fails or refuses, nothing is cut. Rendered only when set; an adapter without
  them keeps every result in Off and Warn (Enforce: see values.yaml); anything that is not a whole number from 1 to 2147483647 fails the render (also
  a fractional value and a value above Int32).
*/}}
{{- range $key, $env := dict "defaultTake" "OCTO_RUNTIMEREADGUARD__DEFAULTTAKE" "maxResultTake" "OCTO_RUNTIMEREADGUARD__MAXRESULTTAKE" }}
{{- if and (hasKey $readGuard $key) (not (kindIs "invalid" (get $readGuard $key))) }}
- name: {{ $env }}
  value: {{ include "octo-mesh.runtimeReadGuardNumber" (list $key (get $readGuard $key)) | quote }}
{{- end }}
{{- end }}
{{- /*
  AB#10093 - mode of the runtime engine's default writer rule (octo-construction-kit-engine,
  DataPermissions:DefaultWriters:Mode): a caller without a role of the type's writer set may not write an
  entity of a type no enforced data policy governs. The communication operator projects the cluster's mode
  (OperatorOptions.DefaultWriteMode) as dataPermissions.defaultWriteMode (lowest layer) and passes it as the lower
  bound dataPermissions.minimumWriteMode with --set, which no values file overrides. The adapter runs the higher of
  the two (Off < AuditOnly < Enforce): a per-adapter ValueOverride may raise the mode, never lower it below the
  cluster's (Odin's decision on AB#10093). No bound (an operator without it) = no lower bound.
  Always rendered (unset, null or "" = AuditOnly, the engine default) so the mode is readable in
  `kubectl describe pod`. Anything but Off, AuditOnly or Enforce as a string fails the render; an unquoted Off in
  a values file is the YAML boolean false and fails with a hint instead of silently switching the rule off.
*/}}
{{- $dataPermissions := .Values.dataPermissions }}
{{- if kindIs "invalid" $dataPermissions }}
{{- $dataPermissions = dict }}
{{- end }}
{{- if not (kindIs "map" $dataPermissions) }}
{{- fail (printf "dataPermissions must be a map with the key defaultWriteMode, got '%v'" $dataPermissions) }}
{{- end }}
{{- range $k, $_ := $dataPermissions }}
{{- if not (has $k (list "defaultWriteMode" "minimumWriteMode" "typeRolesMode" "minimumTypeRolesMode")) }}
{{- fail (printf "dataPermissions.%s is not a known value: the default writer mode is set only by dataPermissions.defaultWriteMode, the mode of the per-type writer sets only by dataPermissions.typeRolesMode (Off, AuditOnly or Enforce)" $k) }}
{{- end }}
{{- end }}
{{- $defaultWriteMode := $dataPermissions.defaultWriteMode }}
{{- if kindIs "bool" $defaultWriteMode }}
{{- fail (printf "dataPermissions.defaultWriteMode must be Off, AuditOnly or Enforce as a string, got the YAML boolean '%v' (write \"Off\" in quotes)" $defaultWriteMode) }}
{{- end }}
{{- if or (kindIs "invalid" $defaultWriteMode) (and (kindIs "string" $defaultWriteMode) (eq $defaultWriteMode "")) }}
{{- $defaultWriteMode = "AuditOnly" }}
{{- end }}
{{- $writeModes := list "Off" "AuditOnly" "Enforce" }}
{{- if not (and (kindIs "string" $defaultWriteMode) (has $defaultWriteMode $writeModes)) }}
{{- fail (printf "dataPermissions.defaultWriteMode must be Off, AuditOnly or Enforce, got '%v'" $defaultWriteMode) }}
{{- end }}
{{- $minimumWriteMode := $dataPermissions.minimumWriteMode }}
{{- if not (or (kindIs "invalid" $minimumWriteMode) (and (kindIs "string" $minimumWriteMode) (eq $minimumWriteMode ""))) }}
{{- if not (and (kindIs "string" $minimumWriteMode) (has $minimumWriteMode $writeModes)) }}
{{- fail (printf "dataPermissions.minimumWriteMode must be Off, AuditOnly or Enforce, got '%v' (the communication operator sets it)" $minimumWriteMode) }}
{{- end }}
{{- $rank := dict "Off" 0 "AuditOnly" 1 "Enforce" 2 }}
{{- if lt (get $rank $defaultWriteMode) (get $rank $minimumWriteMode) }}
{{- $defaultWriteMode = $minimumWriteMode }}
{{- end }}
{{- end }}
- name: OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE
  value: {{ $defaultWriteMode | quote }}
{{- /*
  AB#10577 - mode of the engine's per-type writer sets (DataPermissions:DefaultWriters:TypeRolesMode; e.g. the
  deploy-deciding System.Communication types need CommunicationManagement or TenantManagement). The communication
  operator projects the cluster's mode (OperatorOptions.TypeRolesMode) as dataPermissions.typeRolesMode and passes it as
  the lower bound dataPermissions.minimumTypeRolesMode with --set. Rendered as
  OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE only when one of the two is set; both unset renders nothing (engine
  default AuditOnly, an upgraded chart changes no adapter). The adapter runs the higher of typeRolesMode and the bound
  (Off < AuditOnly < Enforce); without a bound the floor is the engine default AuditOnly, so a per-adapter ValueOverride
  may raise the mode. The chart cannot tell the operator's --set from a workload's own minimumTypeRolesMode: while the
  cluster sets no mode (no --set), a workload could render Off here, and the operator refuses such a rendered release
  against the floor AuditOnly (WorkloadContextValuesBuilder.TypeRolesModeCheckBound). Anything but Off, AuditOnly or
  Enforce as a string fails the render; an unquoted Off is the YAML boolean false and fails with a hint.
*/}}
{{- $typeRolesMode := $dataPermissions.typeRolesMode }}
{{- if kindIs "bool" $typeRolesMode }}
{{- fail (printf "dataPermissions.typeRolesMode must be Off, AuditOnly or Enforce as a string, got the YAML boolean '%v' (write \"Off\" in quotes)" $typeRolesMode) }}
{{- end }}
{{- $typeRolesSet := not (or (kindIs "invalid" $typeRolesMode) (and (kindIs "string" $typeRolesMode) (eq $typeRolesMode ""))) }}
{{- if and $typeRolesSet (not (and (kindIs "string" $typeRolesMode) (has $typeRolesMode $writeModes))) }}
{{- fail (printf "dataPermissions.typeRolesMode must be Off, AuditOnly or Enforce, got '%v'" $typeRolesMode) }}
{{- end }}
{{- $minimumTypeRolesMode := $dataPermissions.minimumTypeRolesMode }}
{{- $typeRolesBoundSet := not (or (kindIs "invalid" $minimumTypeRolesMode) (and (kindIs "string" $minimumTypeRolesMode) (eq $minimumTypeRolesMode ""))) }}
{{- if and $typeRolesBoundSet (not (and (kindIs "string" $minimumTypeRolesMode) (has $minimumTypeRolesMode $writeModes))) }}
{{- fail (printf "dataPermissions.minimumTypeRolesMode must be Off, AuditOnly or Enforce, got '%v' (the communication operator sets it)" $minimumTypeRolesMode) }}
{{- end }}
{{- if or $typeRolesSet $typeRolesBoundSet }}
{{- $typeRolesRank := dict "Off" 0 "AuditOnly" 1 "Enforce" 2 }}
{{- $typeRolesFloor := ternary $minimumTypeRolesMode "AuditOnly" $typeRolesBoundSet }}
{{- $effectiveTypeRolesMode := $typeRolesFloor }}
{{- if and $typeRolesSet (gt (get $typeRolesRank $typeRolesMode) (get $typeRolesRank $typeRolesFloor)) }}
{{- $effectiveTypeRolesMode = $typeRolesMode }}
{{- end }}
- name: OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE
  value: {{ $effectiveTypeRolesMode | quote }}
{{- end }}
{{- if .Values.authUri }}
- name: OCTO_ADAPTER__AUTHORITYURL
  value: {{ .Values.authUri | quote }}
{{/*
  AB#5072 — the adapter's OUTBOUND credential.

  `AUTHORITYURL` above is the INBOUND direction: the issuer that secured
  `FromHttpRequest@2` routes accept on tokens presented TO the adapter
  (MeshAdapterConfiguration.AuthorityUrl, adapter repo). `ISSUERURI` is the
  identity service the adapter authenticates ITSELF against before it connects
  to `/{tenantId}/adapterHub` (AdapterOptions.IssuerUri, octo-communication-sdk).

  Both are fed from the SAME `authUri` value on purpose — one identity service
  issues and validates both directions, so a second chart value could only ever
  drift. The two config keys exist because AdapterOptions lives in the SDK and
  must also serve adapters that have no MeshAdapterConfiguration (Loxone,
  Modbus, Zenon, the simulation plug); the chart is where they are tied back
  together. It must be the PUBLIC issuer address, not a cluster-internal
  service name: OIDC discovery runs against it and the communication controller
  validates the issuer of the resulting token.
*/}}
- name: OCTO_ADAPTER__ISSUERURI
  value: {{ .Values.authUri | quote }}
{{- end }}
{{/*
  AB#5232 — split-horizon issuer widening. Indexed env vars because
  MeshAdapterConfiguration.AdditionalValidIssuers is a string array
  (OCTO_ADAPTER__ADDITIONALVALIDISSUERS__0, __1, ...). Rendered independently
  of authUri: the entries only widen the issuer string comparison, and an
  adapter whose authority comes from its compiled-in default (local dev) must
  still be able to accept extra issuers.
*/}}
{{- range $i, $issuer := .Values.additionalValidIssuers }}
- name: OCTO_ADAPTER__ADDITIONALVALIDISSUERS__{{ $i }}
  value: {{ $issuer | quote }}
{{- end }}
{{/*
  Client id of the adapter's own confidential OAuth client — the
  `ServiceAccountConfiguration` the communication controller provisions per
  adapter (AB#5027) and projects onto this path as a `ValueOverride` at deploy
  time. Omitted when unset: `AdapterOptions.IsEnabled` is
  `IssuerUri && ClientId`, so an unconfigured adapter acquires no token and
  connects anonymously exactly as the whole fleet does today. Rendering it as
  an empty string would be the same thing, but the absent env var keeps the
  "nothing was configured here" state readable in a `kubectl describe pod`.
*/}}
{{- if .Values.serviceAccountClientId }}
- name: OCTO_ADAPTER__CLIENTID
  value: {{ .Values.serviceAccountClientId | quote }}
{{- end }}
{{/*
  🔴 Secret-flagged. The controller marks the matching `ValueOverride`
  `IsSecret=true`, so the operator materialises it into `{release}-octo-secrets`
  and hands this path a `{valueFrom: {secretKeyRef: ...}}` map instead of the
  plaintext — `octo-mesh.secretEnv` accepts both shapes, exactly as
  `secrets.rabbitmq` does. The value must never be rendered into the pod spec
  as a literal, and never into a values file that ends up in a helm release
  secret in cleartext.

  Guarded by `if` because `octo-mesh.secretEnv` FAILS on an empty value (that
  is deliberate for the mandatory cluster secrets) while this one is optional
  by design — see the `ClientId` note above.
*/}}
{{- if .Values.secrets.serviceAccountClientSecret }}
{{ include "octo-mesh.secretEnv" (dict "envName" "OCTO_ADAPTER__CLIENTSECRET" "value" .Values.secrets.serviceAccountClientSecret "legacyKey" "serviceAccountClientSecret" "context" .) }}
{{- end }}
{{/*
  AB#5449 — IronOCR licence key for `PdfOcrExtraction@1`. Until now it sat in
  plain text in the node's source, so every rotation was a code change and every
  clone of the repository carried a live commercial key. It travels the same way
  the services' AutoMapper key does: configuration at deploy time, never
  compiled in.

  Secret-flagged, so `octo-mesh.secretEnv` is used rather than a literal env
  var — it accepts both the plaintext string and the
  `{valueFrom: {secretKeyRef: ...}}` map the operator materialises, exactly like
  `secrets.serviceAccountClientSecret` above.

  Guarded by `if` for two reasons: `octo-mesh.secretEnv` FAILS on an empty value,
  and this key is optional BY DESIGN. Only one node needs it and most tenants
  never run OCR, so an adapter without it must still start and serve everything
  else — `PdfOcrExtraction@1` fails on first use with a message naming this
  setting. A startup requirement here would take every adapter in the estate
  down the day the licence expires, including the ones that never OCR anything.
*/}}
{{- if .Values.secrets.ironOcrLicenseKey }}
{{ include "octo-mesh.secretEnv" (dict "envName" "OCTO_ADAPTER__IRONOCRLICENSEKEY" "value" .Values.secrets.ironOcrLicenseKey "legacyKey" "ironOcrLicenseKey" "context" .) }}
{{- end }}
{{- end }}
