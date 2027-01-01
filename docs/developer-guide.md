---
description: "Comprehensive developer guide of the adapter: architecture, every pipeline node, execution flow, configuration and HTTP handling."
background: true
---

# Octo Mesh Adapter - Developer Documentation

This document provides comprehensive documentation of the Octo Mesh Adapter's functionality, architecture, and configuration options for developers.

## Table of Contents

1. [Overview](#overview)
2. [Architecture](#architecture)
3. [Pipeline Nodes](#pipeline-nodes)
   - [Extract Nodes](#extract-nodes)
   - [Transform Nodes](#transform-nodes)
   - [Load Nodes](#load-nodes)
   - [Trigger Nodes](#trigger-nodes)
4. [Core Services](#core-services)
5. [Pipeline Execution Flow](#pipeline-execution-flow)
6. [Configuration](#configuration)
7. [HTTP API Handling](#http-api-handling)
8. [Additional Features](#additional-features)

---

## Overview

The Octo Mesh Adapter is an ETL (Extract-Transform-Load) pipeline execution engine built on .NET 11.0. It provides a flexible, node-based architecture for creating data processing workflows that can be triggered by various events including HTTP requests, entity changes, commands, and notifications.

### Key Capabilities

- **Data Extraction**: Retrieve entities from MongoDB, execute queries, and enrich data from external sources
- **Data Transformation**: Map values, create update information, process documents (Excel, PDF), integrate AI services
- **Data Loading**: Persist changes to MongoDB, store time-series data in CrateDB, send email notifications
- **Event-Driven Triggers**: HTTP endpoints, entity watchers, command bus, email reception

---

## Architecture

### Project Structure

```
octo-mesh-adapter/
├── src/
│   ├── MeshAdapter/                    # Main executable service
│   │   └── Program.cs                  # Startup & configuration
│   ├── MeshAdapter.Sdk/                # SDK implementation
│   │   ├── Nodes/                      # Pipeline node implementations
│   │   │   ├── Extract/                # Data retrieval nodes
│   │   │   ├── Transform/              # Data processing nodes
│   │   │   ├── Load/                   # Persistence nodes
│   │   │   └── Trigger/                # Pipeline triggers
│   │   ├── Services/                   # Core services
│   │   ├── Configuration/              # DI & config
│   │   ├── Middlewares/                # HTTP handling
│   │   └── Common/                     # Utilities
│   └── MeshNodes.Sdk/                  # Node configuration definitions
│       ├── Extract/                    # Extract node configs
│       ├── Transform/                  # Transform node configs
│       ├── Load/                       # Load node configs
│       ├── Trigger/                    # Trigger node configs
│       └── PipelineDataTransferObjects/# Common DTOs
└── tests/                              # Unit tests
```

### Node Architecture Pattern

Each pipeline node follows a consistent pattern:
- **Configuration Class** (`MeshNodes.Sdk`): Defines the node's configurable parameters
- **Implementation Class** (`MeshAdapter.Sdk`): Contains the execution logic

---

## Pipeline Nodes

### Extract Nodes

Extract nodes retrieve data from various sources and make it available for pipeline processing.

#### GetRtEntitiesByIdNode

Retrieves runtime entities by their unique identifiers.

| Parameter | Type | Description |
|-----------|------|-------------|
| `CkTypeId` / `CkTypeIdPath` | string | Type identifier (static or path) |
| `RtIds` | ICollection | List of runtime entity IDs |
| `RtIdsPath` | string | JSON path to runtime IDs |
| `FieldFilters` | ICollection | Optional field filtering |
| `Skip` / `Take` | int | Pagination parameters |

**Output**: Retrieved entities at configured target path.

#### GetRtEntitiesByTypeNode

Retrieves all runtime entities of a specified type.

| Parameter | Type | Description |
|-----------|------|-------------|
| `CkTypeId` / `CkTypeIdPath` | string | Type identifier |
| `CkInterfaceId` | string | CK interface id, e.g. `System/Named`. Selects the entities of **all** types that implement the interface, instead of `CkTypeId`; exactly one of the two |
| `FieldFilters` | ICollection | Field-based filtering |
| `SortOrders` | ICollection | Result sorting |
| `Skip` / `Take` | int | Pagination |

**Selecting by CK interface** (`CkInterfaceId`): the node makes one call of the engine's interface query
(`GetRtEntitiesByInterfaceAsync`) and returns the same result shape as the type variant
(`Items` with `CkTypeId` per row, `TotalCount`). v1 limits: `Take` is required (`Skip` defaults to 0) and
`Skip` + `Take` must not exceed 1000; filters and sort orders may only use members of the interface; no text
search, aggregation or navigation. The cost of a page is about (`Skip` + `Take`) x the number of collections the
implementers live in, so filter instead of paging deep, and **index the sort field** in the implementing CK types
(without an index the sort reads every matching row). The node runs with the caller's rights like the type variant
(`Identity`, default `Caller`); types the caller may not read neither appear nor count.

```yaml
- type: GetRtEntitiesByType@1
  ckInterfaceId: System/Named
  skip: 0
  take: 50
  sortOrders:
    - attributeName: Name
      sortOrder: Ascending
  targetPath: $.named
```

Failures carry a stable code, a reason token and parameters (class `RtEntitySelectionException`; the message text is
not the contract): `NODE_CONFIGURATION_INVALID` (reasons `CK_TYPE_AND_CK_INTERFACE_BOTH_SET`,
`CK_TYPE_OR_CK_INTERFACE_REQUIRED`, `CK_INTERFACE_ID_INVALID`, `TAKE_REQUIRED_FOR_INTERFACE`, `PAGING_NEGATIVE`) and
`INTERFACE_QUERY` (the engine's message number 7019 with its reason token and parameters, unchanged).

#### GetAssociationTargetsNode

Fetches entities related through associations.

| Parameter | Type | Description |
|-----------|------|-------------|
| `OriginRtId` / `OriginRtIdPath` | string | Source entity ID |
| `OriginCkTypeId` / `OriginCkTypeIdPath` | string | Source type |
| `TargetCkTypeId` / `TargetCkTypeIdPath` | string | Target type |
| `AssociationRoleId` / `AssociationRoleIdPath` | string | Relationship role |
| `GraphDirection` | enum | Inbound / Outbound / Any |
| `FieldFilters` / `SortOrders` | ICollection | Query refinement |

**Output**: Multi-entity result with association mapping. An `OriginRtIdPath` that resolves to no runtime id writes an
empty array and runs no query; with neither `OriginRtId` nor `OriginRtIdPath` set the node fails.

#### RevealSecretNode

`RevealSecret@1` (concept decision 6) is the only way for a pipeline to obtain the
plaintext of a CK attribute of value type `Secret`. Every other node — `GetRtEntitiesById@1`,
`GetRtEntitiesByType@1`, queries, `FromWatchRtEntity@1` — sees the marker `{"isSet": true|false}`.
A stored value whose key id is not in the adapter's key ring reads as `{"isSet": false, "keyMissing": true}`,
exactly what `RevealSecret@1` returns for it (null). The adapter registers its key ring as the classifier
of the pipeline serialiser at startup (`PipelineSecretMarkerRegistration`). Copying any marker back into
`CreateUpdateInfo@1` / `ApplyChanges@2` means "unchanged".

| Setting | Type | Required | Meaning |
|---|---|---|---|
| `ckTypeId` | RtCkId (string, e.g. `System.Communication/EMailSenderConfiguration`) | one of `ckTypeId` / `ckTypeIdPath` | CK type of the entity |
| `ckTypeIdPath` | JSONPath string | | Path to the CK type id |
| `rtId` | OctoObjectId (24-hex string) | one of `rtId` / `rtIdPath` | Entity id; wins over `rtIdPath` |
| `rtIdPath` | JSONPath string | | Path to the entity id |
| `attributeName` | string | yes | Secret attribute, case-insensitive (`Password`/`password`); a dotted path reaches a Secret inside single `Record` attributes (`Settings.ApiKey`); record arrays are refused |
| `targetPath` | JSONPath string | default `$` | Where the plaintext is written |
| `targetValueWriteMode`, `targetValueKind`, `documentMode` | enums | defaults `Overwrite`, `Simple`, `Extend` | Usual target write options |
| `identity` | `Caller` \| `ServiceAccount` | default `Caller` | Identity the entity is read as (data permissions apply to the read). `System` is refused: it bypasses data permissions and would let any pipeline author reveal every credential of the tenant |
| `description` | string | | Optional description |

```yaml
- type: RevealSecret@1
  ckTypeId: System.Communication/EMailSenderConfiguration
  rtIdPath: $.config.rtId
  attributeName: Password
  targetPath: $.smtp.password
  identity: ServiceAccount
```

Behaviour:
- The entity is read in process and decrypted with `ISecretAttributeProtector.Unprotect`; every reveal
  counts `octo.secrets.decrypt{tenant,ckType,attribute,service}`. The value is never logged.
- Not set (absent, `null`, empty, corrupt) → `null` is written to `targetPath`. A placeholder-looking
  value (`<…>`, `TODO_SET_*`) entered through an API is an ordinary value; only legacy clear-text
  placeholders still waiting for the encrypt sweep read as not set.
- Unknown key id (the value was encrypted with a key that is not in this adapter's key ring, e.g. after
  a restore from another environment) → treated as not set: `null` is written and an error naming the
  key id (never the value) goes to the execution log. The value becomes readable once the key is added.
- A legacy clear-text value (stored before the attribute became Secret) is returned during the
  transition and counted as a plaintext read.
- Unknown CK type or attribute, an attribute that is not `Secret`, an entity that is not found (or not
  readable by the identity), missing key ring (`SecretEncryption:Keys`), strict-mode clear text or a
  damaged value with a known key id fail the node. No error message carries the value.
- The plaintext is registered with `INodeContext.RegisterSecret` before it is written, so debug
  snapshots, dry-run intents, the execution log and `SetPipelineExecutionResult@1` show `***`.

#### Platform-only secrets

A secret default declared on an Application (`System.Communication/Application.SecretDefaults[].SecretValue`) and
projected by the Communication Controller into every served tenant (`System.Communication/SecretDefault.Value`) is
**platform-only**: it may be used only inside platform building blocks that return a result and never the value. No
tenant pipeline, user or role, tenant administrators included, can obtain it.

- `RevealSecret@1` fails **before it reads anything** when the resolved CK type is `System.Communication/SecretDefault`
  (or derives from it) or when `attributeName` starts with the `SecretDefaults` record array of
  `System.Communication/Application`, for the identities `Caller` and `ServiceAccount` alike. The error names the type or
  attribute and never a value, and `targetPath` stays unset. Other Secret attributes behave as before.
  (`RevealSecret@1` cannot address record array members at all - it refuses them with "record arrays are not
  supported" - so the explicit refusal is a named rule on top of that, not the only line of defence.)
- `VerifyCaptcha@1` is the platform building block that **uses** a secret default: it reads the
  `SecretDefault` itself, in the executing tenant only and only by its well-known name, and returns only a verdict
  (see the node below).
- `GetPipelineConfigByCkTypeId@1` fails for the type id `System.Communication/SecretDefault` before it reads the
  configuration. The controller never puts a `SecretDefault` into the configuration list of an adapter either.
- The rule is one predicate, `Common/PlatformOnlySecrets` (by CK type, in code - no CK or engine change). Every node
  that decrypts a Secret must call it before it reads.
- `SecretDecryptionCallSiteArchitectureTests` lists every call of `ISecretAttributeProtector.Unprotect` /
  `RevealOrNull` in `src/` and fails when one is not on its allow-list (today `RevealSecretNode`,
  `ServiceAccountTokenService` and `VerifyCaptchaNode`). **A new decrypting node** is added to that list in the same change, calls
  `PlatformOnlySecrets` before it reads, and gets a test next to the `SecretDefault` ones in `RevealSecretNodeTests`.

#### Secret attributes in the other nodes

- **Reads** put only the marker into the data context. Change streams (`FromWatchRtEntity@1`) are not
  normalised by the repository; strings found in Secret slots are wrapped by CK attribute type
  (`Common/SecretAttributes.MaskLegacyValues`) so they serialise as the marker too.
- **Writes**: a string written into a Secret attribute with `CreateUpdateInfo@1` is new input; the
  engine encrypts it on `ApplyChanges@2`. Because the update crosses the data context, the node keeps
  the plaintext as a plain string (a pending `RtSecretValue` would serialise as the marker and arrive as
  "unchanged") and registers it as secret. A marker copied from a read means "unchanged"; `null` clears.
  `ApplyChanges@2` merges `ClearSecretAttributes` of several updates for one entity.
- **Type-switch nodes** (`ConvertDataType@1`, `SetPrimitiveValue@1`, `If@1`, `Switch@1`,
  `ExecuteCSharp@1`, `DataMapping@1`) fail with "Secret not supported" for value type `Secret` or a
  marker at a path they read. Test `….isSet` as Boolean instead.
- **Credentials from configuration** (SMTP password, SFTP password/key, Graph/bot client secrets,
  Discord token, Grafana admin password, HTTP API keys, Anthropic key) are registered as secret when a
  node resolves them, so they are masked in diagnostics.
- **Configurations copied into the data context** (`GetPipelineConfigByCkTypeId@1`, and the SDK's
  `GetPipelineConfigByWellKnownName@1`) carry Secret values revealed by the controller; their values are
  registered as secret first. The Secret attribute names come from `CkConfigurationSecretAttributeResolver`
  (CK cache, top level and record members, replaces the SDK's no-op `IConfigurationSecretAttributeResolver`);
  an unresolvable type falls back to the known System.Communication credential names with a warning.
- `ServiceAccountTokenService` decrypts a Secret-typed `ClientSecret` in process; a secret that is set
  but cannot be decrypted, or whose key id is not in the key ring, yields no token (error log without
  the value) instead of falling back to impersonation.

#### GetRtEntitiesByWellKnownNameTypeNode

Retrieves entities by semantic well-known name identifiers.

#### GetOrCreateRtEntitiesByTypeNode

Fetches existing entities or creates them if not found (idempotent retrieval).

#### GetNumberRangeGapReportNode

Writes the gap report of a number range for one fiscal year to `TargetPath`: the numbers from the range's start value
to the fiscal year's current value that no released document carries (`missing`, intervals) and those more than one
document carries (`duplicates`, with every document). A thin mapping of
`ITenantRepository.GetNumberRangeGapReportAsync`; the report counts the documents the node's identity may read. A
pipeline without a verified principal reads as its service account, which sees only the documents its data permissions
allow, or as the system session when no service account is configured, which sees every document of the range. Details
and the output shape: [nodes-extract.md](nodes-extract.md).

| Parameter | Type | Description |
|-----------|------|-------------|
| `NumberRange` / `NumberRangePath` | string | Well-known name of the range (`autoIncrementReference` of the number attribute) |
| `FiscalYear` / `FiscalYearPath` | int | Fiscal year; required for a range with fiscal-year periods |
| `Identity` | `Caller` (default), `ServiceAccount`, `System` | Session the report is read with |
| `TargetPath` | string | Where the report is written |

#### GetQueryByIdNode

Executes a persisted query entity (`RtPersistentQuery`) by its RtId and writes a `QueryResult`
(`Columns` + `Rows`) to `TargetPath`. The concrete query kind is resolved from the loaded entity, so
the caller does not need to know it in advance.

| Parameter | Type | Description |
|-----------|------|-------------|
| `QueryRtId` | OctoObjectId | RtId of the persisted query entity |
| `Skip` / `Take` | int? | Paging. Runtime queries: DB paging for simple, in-memory for grouped, ignored for aggregation. Stream-data: offset / page size for simple, in-memory over the bins for downsampling, ignored for aggregation and grouped aggregation (a single row resp. one row per group) |
| `FieldFilters` | collection | Additional field filters AND-combined with the query's persisted filters |
| `From` / `To` | DateTime? | Stream-data only: override the persisted time range |
| `Limit` | int? | Stream-data only: override the persisted row cap — for a downsampling query the bucket count, which doubles as the archive selection's target point count |
| `FromPath` / `ToPath` / `LimitPath` | string | Stream-data only: read the same three values from the pipeline data via JSONPath |
| `Aggregation` | AggregationTypesDto? | Downsampling only: override the aggregation persisted on every column of the query (Count / Minimum / Maximum / Average / Sum) |

**Time range from pipeline data.** `From` / `To` / `Limit` can alternatively be read from the data
context with `FromPath` / `ToPath` / `LimitPath`, for ranges computed upstream (HTTP trigger,
preceding node) instead of configured on the node. Precedence per value: literal (`From`) →
path (`FromPath`) → value persisted on the query entity. Timestamps may be ISO-8601 strings or
date/time values; a value without a time-zone offset (`"2026-06-01T00:00:00"`) is read as UTC — for a
literal `From` / `To` as well as for a path value, on every stream-data query kind — so the adapter's
local time zone never shifts the queried window. A path that resolves to nothing falls back to the
persisted value and logs a warning; a value that is present but not a date/time (or not an integer for
`LimitPath`) fails the node instead of silently widening the range. For a multi-match JSONPath the
first match is used.

**Supported query types:**

| Query entity | Path | Result shape |
|--------------|------|--------------|
| `RtSimpleRtQuery` | runtime graph query | one row per entity (RtId, CkTypeId, projected columns) |
| `RtAggregationRtQuery` | runtime graph query | single row of aggregate values |
| `RtGroupingAggregationRtQuery` | runtime graph query | one row per group (group keys + aggregates) |
| `RtSimpleSdQuery` | stream-data repository | **time series**: leading `Timestamp` column + projected columns, one row per data point |
| `RtAggregationSdQuery` | stream-data repository | single row of aggregate values (RtId null) |
| `RtGroupingAggregationSdQuery` | stream-data repository | one row per group (group-by columns + aggregates, RtId null) |
| `RtDownsamplingSdQuery` | stream-data repository | **binned time series**: leading `Timestamp` (bin start) + one column per aggregation, one row per bin (empty bins carry null aggregates) |

Stream-data queries are executed against the tenant's `IStreamDataRepository` (obtained via
`ISystemContext.FindTenantContextAsync(...).GetStreamDataRepository()`), reading the `CkArchive`
referenced by the query's `ArchiveRtId`. Projected values are keyed in the engine result by their
physical CrateDB column name (attribute path with dots stripped, lower-cased — e.g. `amount.value`
→ `amountvalue`); aggregate values by `{physicalColumn}_{funcToken}` (e.g. `amountvalue_sum`). The
node resolves both forms so the `QueryResult` headers keep the caller's original attribute paths.
Errors surface through the standard pipeline-exception channel (query not found, missing
`ArchiveRtId`, stream data not enabled, execution failure; for a downsampling query additionally: no
aggregation columns, an incomplete or inverted time range, a non-positive bucket count, an
unsupported `Aggregation` override, and a failure inside the archive selection) — no silent empty
results.

**Downsampling** (`RtDownsamplingSdQuery`). Executed via
`IStreamDataRepository.ExecuteDownsamplingQueryAsync`: the window is cut into `Limit` DATE_BIN
buckets and each persisted column is aggregated per bucket. `From`, `To` and a positive `Limit`
(the *bucket count*, not a row cap) are mandatory for this query type — resolved through the same
literal → path → persisted chain as every other stream-data query, and validated on the node so a
misconfiguration surfaces as a pipeline exception rather than a storage-layer error. A query without
aggregation columns is rejected as well. `Skip` / `Take` page the returned bins **in memory** — the
bin axis is generated, not paged, so the storage layer ignores offset / page size on this path. The
engine additionally clamps the requested bucket count down to the number of distinct source bins in
range, so a sparsely-populated window can return fewer bins than requested.

**Resolution-aware archive selection**. Inherent to a downsampling query — there is no
switch to turn it on or off, because choosing the archive is part of answering the query. Instead of
reading the archive persisted on the query, the node asks `SeriesResolutionService` — composed per
tenant from `GetArchiveRuntimeStore()`, a `RollupDependencyGraph` over
`GetRollupArchiveRuntimeStore()` and `GetArchiveCoverageProvider()`, the same way the
asset-repository GraphQL field `streamData.resolveSeriesQuery` and the MCP tool
`resolve_series_query` do — which archive of the
family (the persisted base archive plus its transitive rollups) can answer the window at the
requested number of points. Whether that archive is then actually read is decided by the exactness
check further down. The effective `Limit` doubles as the target point count and the first column's
attribute path is the source path the resolver matches a rollup on.

The required aggregation is never guessed (decision O2): it is the first column's persisted
aggregation, or the node's optional `Aggregation` override. That override mirrors exactly what a
query definition can carry (Count, Minimum, Maximum, Average, Sum) and, when set, replaces the
aggregation on **every** column of the query — so the values read back are the ones the selected
rollup actually stores. The remaining members of the aggregation enum are rejected with an
actionable error: a time-weighted average and a state duration need per-column metadata (carry
lookback, comparison value) the node has no way to supply.

**The result never depends on which archive was read.** `From`, `To` and `Limit` are executed exactly as
the query defines them, and a rollup is only read when it answers the query *identically* to the archive
persisted on it — so running a query through this node and running it in the query editor can never
disagree. The bin geometry is never adjusted to fit the rollup.

The reason a rollup can disagree at all: the storage layer bins with an interval of `(To - From) / Limit`
anchored on `From`, and a windowed source only contributes a row to a bin when its whole window fits
inside it. A coarser rollup therefore reproduces the base archive exactly only when every stored bucket
lies completely inside one bin. The node checks that before accepting the rollup:

| Condition | Why |
|---|---|
| bin width is a whole multiple of the rollup's bucket size | otherwise one bucket per bin straddles a boundary and is dropped |
| `From` sits on the rollup's bucket grid (tick-anchored, as the write path aligns it) | otherwise *every* bucket straddles a boundary |
| alignment is fixed-size, not calendar (day / week / month / year) | a fixed-width bin cannot line up with civil buckets that shift with DST |
| the rollup's watermark covers `To` | otherwise the newest bins read low |

If any condition fails the persisted archive is read and the reason is logged as a warning, because it is
nearly always a query-definition detail the author can fix. Worked example from the field: a
7-day window with **10** buckets gives 16 h 48 min bins over an hourly rollup — not a multiple, so one
hour per bin would fall out (measured: 8 of 168 hours, −4.1 % on the total and −27 % on a single bin,
because the dropped hour may be a load peak). The same window with **12** buckets gives 14 h bins, the
rollup is used, and the values match the base archive to the last digit. As a rule of thumb: pick a
`Limit` that divides the range into whole multiples of the rollup's bucket size.

The archive actually queried is reported at info level together with the bin width and the rollup's
bucket size, so the origin of the numbers is visible without guesswork.

Every non-`Ok` signal (`ResolutionLimited`, `NoSuitableRollup`, `UnknownBaseGrain`, `EmptyLadder`,
`CoverageLimited`) is reported as a warning as well. `CoverageLimited` says the finest
matching rung holds no data as far back as the requested start, so the resolver named a coarser rung
whose history does reach it; whether that rung is then read is still the exactness check's decision
alone, so a bin-compatible `FixedSize` fallback is used and a calendar-aligned one is not. The
coverage the filter reasons about is measured, and memoised for `StreamDataCoverageCacheTtlSeconds`
(60 s by default) so the resolution does not re-probe CrateDB on every pipeline run. The resolver's own point count is informational only and never overrides
the query's bucket count. `EmptyLadder` and a tenant without a rollup-archive store fall back to the
persisted archive, which is why a plain raw archive without rollups behaves exactly as it would without
any selection at all.

#### GetStreamDataNode

`GetStreamData@1` reads rows straight out of a stream data archive. It is the ad-hoc counterpart of
`GetQueryById@1`: archive, columns, time range, filters and sorting are configured on the node, so no
persisted query entity is needed. Writes a `QueryResult` (`Columns` + `Rows`) to `TargetPath`, which
`QueryResultToMarkdownTable@1` can consume directly.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ArchiveRtId` | OctoObjectId | RtId of the archive to read. Must be activated. Required |
| `Columns` | collection\<string\> | Attribute paths to project (e.g. `Temperature`, `Amount.Value`), or a formula column's name. **Empty reads the whole archive**: every data column it declares, preceded by `WellKnownName` |
| `WellKnownNames` | collection\<string\> | Restrict to source entities with these well-known names — `Equals` for one value, `In` for several |
| `WellKnownNamesPath` | string | JSONPath alternative to `WellKnownNames`; accepts a scalar, an array or a multi-match path |
| `RtIds` / `RtIdsPath` | collection\<string\> / string | Restrict to these source entities. Emitted as an `In` filter on the identity column |
| `FieldFilters` | collection | Additional filters on projected or standard columns, AND-combined |
| `SortOrders` | collection | Sort order, by the column names as they appear in the result (see „Column names" below) |
| `Skip` / `Take` | int? | Offset / page size of the read |
| `From` / `To` | DateTime? | Time range (UTC). Both boundaries are independently optional; a one-sided range leaves the other open |
| `FromPath` / `ToPath` | string | Read the boundaries from the pipeline data instead |
| `Limit` | int? | Row cap. Must be greater than zero when set. Independent of `Skip`/`Take` |
| `LimitPath` | string | Read the row cap from the pipeline data |
| `GapsTargetPath` | string | Where to write the coverage report. Setting it turns gap detection on |
| `ExpectedInterval` | TimeSpan? | Interval the gap counts use, greater than zero. Defaults to the archive's declared period |
| `GapsOnly` | bool | Report gaps only, skip reading the data |
| `MaxGapScanRows` | int? | Row cap for the coverage scan (default 200000), greater than zero |

**Precedence and UTC.** Per value the literal wins over the JSONPath variant. Timestamps may be
ISO-8601 strings or date/time values; a value without a time-zone offset (`"2026-07-01T00:00:00"`) is
read as UTC, not as the adapter host's local time, so the queried window never shifts with
the server's zone. A path that resolves to nothing leaves the value unset and logs a warning; a value
that is present but not a date/time (resp. not an integer for `LimitPath`) fails the node rather than
silently widening the range.

**Result shape.** A leading `Timestamp` column, then the projected columns. On a windowed archive
(time-range or rollup) `WindowStart` and `WindowEnd` are inserted after `Timestamp` — those archives
have no `timestamp` column of their own, the storage layer aliases `window_end` as the time axis, and
the window columns only reach the result when they are projected explicitly. Values are keyed in the
engine result by their physical CrateDB column name; the node asks the storage layer's field resolver
for that key and maps it back, so the headers keep the attribute paths you configured.

**Reading a whole archive.** Leaving `Columns` unset projects every data column the archive declares
and adds a `WellKnownName` column ahead of them — reading an entire archive is almost always
about several source entities, and the name is what tells their rows apart. So the minimal
configuration, just an `archiveRtId`, already returns usable data:

```
Timestamp | WindowStart | WindowEnd | WellKnownName | Energy | DataQuality
```

Formula (computed) columns are included and are addressed by their **name**, not by an attribute path
— they have none. A column whose backfill has not committed yet is absent, because the storage layer
hides it until then; it appears once its backfill completes. When `Columns` *is* set, the list is
honoured exactly as given — no `WellKnownName` is added, and it can be requested there like any other
column (`rtWellKnownName`).

The one exception is the time axis and, on a windowed archive, the row window: `Timestamp`,
`WindowStart` and `WindowEnd` are emitted for every row regardless, so naming one of them in `Columns`
would only append a second, identical column. Such an entry is dropped instead — the column still
appears, just once. Both spellings are recognised, the result header and the physical name
(`window_start`), because the check runs on the resolved column.

> Note on formulas: a formula binds to the **physical** column names — lower-cased and dot-stripped —
> so a column at path `Amount.Value` is referenced as `amountvalue`, not `Amount.Value`. That concerns
> writing the formula in the Studio, not reading the column through this node.

**Column names in `SortOrders` and `FieldFilters`.** Use the names as they appear in the result:
`Timestamp`, `WindowStart` / `WindowEnd` (windowed archives only), `WellKnownName`, or any column the
archive declares. The node translates those onto the physical storage columns — `WindowStart` →
`window_start`, and `Timestamp` → `window_end` on a windowed archive, which has no `timestamp` column
of its own.

Names are resolved through the storage layer's own field resolver, which is also what makes a formula
column readable: after a formula change its physical column is versioned (`{base}__v{N}`) and cannot
be derived from the name.

The translation is what makes the node's own vocabulary work at all: the storage layer knows
`window_start`, not `WindowStart`, and its lookup is case-insensitive but not separator-insensitive.
Without it a sort on the header the node itself emits would not reach the column it names.

The node additionally rejects any name that is neither a result header nor a column of the archive,
and the error lists the names that would have worked. A sort on `WindowStart` against a *raw* archive
is refused for the same reason — that archive has no row window. This check began as a guard against
the storage layer **dropping an unresolvable name without raising anything** (a mistyped sort returned
rows in storage order, a mistyped filter returned too many rows); the storage layer now
validates and rejects on its own, so the node's check is now the earlier and better-worded of two —
it can name the pipeline, the node and the valid names as the caller writes them.

**Errors** surface through the standard pipeline-exception channel — stream data not enabled for the
tenant, archive not found, a malformed runtime id, an inverted time range, a non-positive `Limit`, an
unknown sort/filter column, and any storage-level failure — so there are no silent empty results.

**Gap detection**. Setting `GapsTargetPath` makes the node additionally check whether the
queried range is actually covered, and write a report there:

```yaml
- type: GetStreamData@1
  archiveRtId: <archiveRtId>
  from: 2026-07-01T00:00:00
  to:   2026-07-02T00:00:00
  targetPath:     $.data
  gapsTargetPath: $.gaps
```

Reported **per source entity** — a missing quarter-hour on one meter must not be hidden by another
meter delivering. Each series carries its gaps as time ranges with duration and missing-interval
count, plus `isComplete`; the report as a whole carries `seriesCount`, `seriesWithGapsCount` and its
own `isComplete`, so a following `If@1` can branch on one field.

How it works: every stored `[window_start, window_end)` in the range is clamped to it, overlapping
and adjacent windows are merged, and whatever the merge does not cover is a gap. That needs **no**
declared period — a `TimeRangeArchive`'s `Period` is advisory and may be null — and it copes with
windows of differing length. A known interval (`ExpectedInterval`, else the archive's `Period`) only
adds the counts; without one the gaps are still reported as ranges and the node warns once.

Three things worth knowing:

- **Requires a windowed archive** (time-range or rollup) and both time boundaries. A raw archive
  stores single timestamps and has no interval coverage to judge — the node refuses rather than
  inventing an answer.
- **It runs its own query**, deliberately separate from the data query, whose `Limit`/`Skip`/`Take`
  would hide rows and make the scan report gaps that are not there. `MaxGapScanRows` (default
  200 000) bounds it; exceeding the cap fails the node instead of reporting from a truncated scan.
  A non-positive cap or `ExpectedInterval` is rejected rather than quietly replaced by the default —
  a configured value that means nothing is a mistake worth naming. To scan without a practical cap,
  use the largest possible integer, not zero.
- **An entity that delivered nothing at all is invisible** to a coverage scan — it simply has no
  rows. Where `RtIds` names the expected entities, each one without rows is reported as a
  full-range gap instead; otherwise the limitation stands and the node logs it.

Overlapping windows are not gaps and do not fail anything — the storage concept allows them — but
they are flagged per series as `hasOverlaps` and warned about once, because a sum over them counts
the overlap twice.

Not in scope for this node: downsampling and resolution-aware rollup selection. Both are covered by
`GetQueryById@1` with a persisted `RtDownsamplingSdQuery`; `GetStreamData@1` always reads exactly the
archive it was configured with, so the numbers never depend on an archive choice made behind the
caller's back.

One consequence worth knowing: the node exposes no time-zone option, so the resolver resolves in UTC and a
calendar-aligned rollup stored in another zone is already excluded from the ladder. Since the exactness
check rejects calendar-aligned rollups regardless of their zone, that resolver detail cannot influence the
result at all — the only rungs ever read are fixed-size ones.

#### AggregateStreamDataNode

`AggregateStreamData@1` condenses archive columns into key figures over a time range — the sum of a
month's energy, the maximum data quality in that month. Sibling of `GetStreamData@1`, which returns
the rows themselves. Writes a `QueryResult` to `TargetPath`.

```yaml
- type: AggregateStreamData@1
  archiveRtId: <archiveRtId>
  aggregations:
    - attributePath: Energy
      function: SUM
    - attributePath: DataQuality
      function: MAXIMUM
  groupBy: [ rtId ]
  from: 2026-07-01T00:00:00
  to:   2026-08-01T00:00:00
  requireGapFree: true
  targetPath: $.monthly
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `ArchiveRtId` | OctoObjectId | RtId of the archive to read. Must be activated. Required |
| `Aggregations` | collection | The key figures: `attributePath` + `function`. At least one. Required |
| `GroupBy` | collection\<string\> | Columns to group by, e.g. `rtId` for one row per source entity. Empty means a single row. On raw and time-range archives `row_origin` (`manual` / `automated`) is groupable too, e.g. `[rtId, DataQuality, row_origin]` with `Count` counts manual intervals per series |
| `WellKnownNames` / `WellKnownNamesPath` | collection\<string\> / string | Restrict to these source entities by name |
| `RtIds` / `RtIdsPath` | collection\<string\> / string | Restrict to these source entities by runtime id |
| `FieldFilters` | collection | Additional filters, AND-combined |
| `From` / `To` (+ `…Path`) | DateTime? / string | Time range (UTC), both boundaries independently optional |
| `RequireGapFree` | bool | Only aggregate when the range is fully covered |
| `ExpectedInterval` | TimeSpan? | Interval the completeness check counts in. Defaults to the archive's period |
| `MaxGapScanRows` | int? | Row cap for the completeness check (default 200000) |

**Functions: `COUNT`, `MINIMUM`, `MAXIMUM`, `AVERAGE`, `SUM`, `INTEGRAL`.** `INTEGRAL` is the
engine's step integral over `[from, to)` in value unit x hours (a power column in W gives Wh): the last value
holds until the next row, the last row before `from` carries in, several entities are summed (per group with
`groupBy`), an empty window gives null. It needs both `from` and `to` (refused before the query otherwise) and a
raw archive (the storage layer refuses rollup and time-range archives). `TIME_WEIGHTED_AVERAGE` and
`STATE_DURATION` are refused: they need metadata this node cannot carry — a comparison value, or a
raw archive's LOCF path — and their result keys follow different rules. Use `GetQueryById@1` with a
persisted query that defines the aggregation per column; the error message says so.

**Result shape.** Group-by columns first, then one column per key figure. Without `groupBy` there is
exactly one row, even when storage returned nothing — the values are then null rather than the row
being absent, so a downstream consumer always finds the shape it expects. Aggregating the same path
more than once appends the function to the header (`Energy (Minimum)`), because the result keys are
unique per function but a bare path header would not be.

**`RequireGapFree`** runs the coverage check from `GetStreamData@1`'s gap detection *before* the
aggregation, sharing its scan, row cap and interval fallback. If any entity is short, the node fails
and names the affected series with how much is missing and where the first hole starts. There are no
partial results: an incomplete month must not return a figure that looks valid but is too low. The
guard needs both boundaries and a windowed archive.

Three things it does not do, deliberately:

- **Overlapping windows do not fail the guard.** They are legal per the storage concept, and
  `requireGapFree` promises gap-freedom, not disjointness. They are warned about, because a `SUM`
  counts the overlap twice — react to `hasOverlaps` from `GetStreamData@1`'s report if you must.
- **`AVERAGE` is arithmetic, not time-weighted.** Identical for equal-length windows (the
  quarter-hour case); for variable lengths a time-weighted average is the correct mean, which means
  `GetQueryById@1`.
- **No sorting, paging or row cap.** They have no meaning for an aggregation and are absent from the
  configuration rather than present and ignored.

Column names in `GroupBy`, `FieldFilters` and the `attributePath` values follow the same result
vocabulary and translation as `GetStreamData@1`, with the same refusal for unknown names. On an
aggregation the stakes are higher: a dropped filter inflates the figure, and a dropped group-by
column collapses every group into one row.

#### DetectStreamDataGapsNode

`DetectStreamDataGaps@1` returns, per series of one windowed archive (time-range or rollup),
the missing time ranges `[start, end)` and the number of missing slots over the period `[from, to)` —
with no row limit, so a whole month of a thousand quarter-hourly series is one call. Each missing range
can then be requested again as one request.

```yaml
- type: DetectStreamDataGaps@1
  archiveRtId: <archiveRtId>
  rtIdsPath: $.meteringPoints[*].rtId
  from: 2026-07-01T00:00:00+02:00      # the offset sets the day boundary: July 2026 local
  to:   2026-08-01T00:00:00+02:00
  expectedInterval: 00:15:00           # default: the archive's period
  fieldFilters:
    - attributePath: Amount.Unit
      operator: Equals
      comparisonValue: 1
  targetPath: $.gaps
```

| Parameter | Type | Description |
|-----------|------|-------------|
| `ArchiveRtId` | OctoObjectId | RtId of a windowed archive. A raw archive fails the node. Required |
| `RtIds` / `RtIdsPath` | collection\<string\> / string | The series to check. One of them is required; a path resolving to nothing writes an empty result with a warning |
| `From` / `To` (+ `…Path`) | DateTime? / string | The period, half-open. Both required; give them with their UTC offset, a value without offset is UTC |
| `ExpectedInterval` | TimeSpan? | Length of one slot; defaults to the archive's period. Must be positive; the period may hold fewer than int.MaxValue / 2 slots |
| `FieldFilters` | collection | Only rows matching every filter count as present |
| `ValidityPeriods` / `ValidityPeriodsPath` | collection\<{rtId, from, to}\> / string | Optional validity periods per series, see below. A non-empty inline list wins over the path |

**Validity periods**: each entry is the half-open range `[from, to)` of one series (timestamps with
UTC offset; `to` unset is an open end). A series may have several entries; overlapping or touching ones are
merged. With validity periods set, a series is checked only inside its periods cut to `[from, to)` of the
node: every range is cut exactly at a validity boundary (not rounded to a slot), a gap across a hole between
two periods is reported as two ranges, and the counts cover only those slots (a part slot rounds up, as
everywhere). A series without an entry is neither checked nor reported, and one info line names how many
there were; `seriesCount` counts the series with an entry. A `ValidityPeriodsPath` (an array of objects with
`rtId`, `from`, `to`, or a multi-match path of such objects) that resolves to no entry writes a warning naming
the path and reports no series. An empty inline list counts as not set (like an empty `RtIds`), so the path,
or no validity at all, applies. An entry with `from >= to`, an invalid runtime id or an unreadable timestamp
fails the node naming the entry. Stretches outside every period are not read where that saves work: series
without a period in `[from, to)` are not queried; the per-day COUNT of a batch spans from the first to the
last whole bin the batch's periods touch (bins in a hole between periods included); a bin outside every
period of a series is not read for it, while a partly filled bin is read whole; and the remaining row reads
cover only the union of the batch's periods (so also other series' periods of the same batch). Without
validity periods the node reads and reports exactly as without the option.

```yaml
- type: DetectStreamDataGaps@1
  archiveRtId: <archiveRtId>
  rtIdsPath: $.meteringPoints[*].rtId
  from: 2026-07-01T00:00:00+02:00
  to:   2026-08-01T00:00:00+02:00
  validityPeriodsPath: $.participations   # [{ rtId, from, to? }, ...]
  targetPath: $.gaps
```

**Result** (`TargetPath`): `from`, `to`, `interval` (ISO-8601), `expectedCount` (slots of `[from, to)`;
it does not reflect validity periods, so a completeness ratio of a series valid only part of the period
needs that series' own slot count),
`seriesCount`, `seriesWithGapsCount`, `missingCount` and `series` — only the series with gaps, sorted by
runtime id (ordinal), each with `rtId`, `missingCount`, `hasOverlaps` and `ranges` (`start`, `end`,
`missingCount`, sorted by start). Touching ranges are merged; a series without any data is one range
over the whole period. The ranges and counts are those of `GetStreamData@1`'s gap report for the same
data — both use `StreamDataGapAnalyzer` (coverage of the windows, counts rounded up per range).

**No time zone, no day start, no per-day mode** (decided by Markus 2026-11-22): the day boundary
follows from the offset of `from`/`to` (`2026-07-01T00:00:00+02:00` .. `2026-08-01T00:00:00+02:00` is
the local month July with 2976 quarter-hour slots; gas days start at 06:00 local in a separate call).
Counting is by instants, so a DST change needs no special case.

**How it reads** (`StreamDataGapDetector`): the series go in batches (at most 1000, fewer for long
periods so that days x series stay within the storage cap of 100,000 rows per count). Per batch one
`ExecuteDownsamplingQueryAsync` counts the windows per series and 24-hour bin anchored at `from` (local-day bins, no zone, `BinOrigin` = the UTC time of day of `from`). A bin whose count equals its slot
count is complete and not read; a bin without windows is missing as a whole; only the other bins and a
remainder shorter than a day are read row by row (`window_start` only, in time slices of at least one hour, ordered by the row key and paged). When the
count is not usable — the archive's declared `Period` is not the slot length, the period is shorter than a
day, the slot does not divide a day, `from` is not on a whole minute, or the storage refuses the bins
(windows across a bin boundary) — the batch is read row by row, with the same result. Only the configured
archive is read; no rollup selection, no fallback archive. Overlapping windows are counted once, flagged
with `hasOverlaps` and named in a warning; a storage failure fails the node with the storage message.
Known limit: a window count stands for "every slot delivered" only when the windows are one slot long. An
archive that declares the slot length as its `Period` but stores windows of another length (shorter,
longer or overlapping) inside a bin whose window count equals its slot count hides a hole there, because
such a bin is not read.

#### BackfillFromRtEntityNode

Supplements entities with additional data from MongoDB.

#### GetNotificationTemplateNode

Retrieves notification templates for email and message generation.

| Parameter | Type | Description |
|-----------|------|-------------|
| `NotificationTemplateName` | string | Well-known name of the template (literal) |
| `NotificationTemplateNamePath` | string | Path to the well-known name, when it comes from the data |
| `TargetPath` | string | Where the body template is written |
| `SubjectTargetPath` | string | Where the subject template is written |
| `RenderingTypeTargetPath` | string | Optional. Where the template's `RenderingType` (`Plain` / `Html`) is written |

`RenderingTypeTargetPath` exists so a sender can honour what the template says it is. The node
used to forward subject and body only, which meant the author's choice in the template editor
reached nobody — pair it with `SendEMail@2`'s `BodyFormatPath`. A pipeline that does not ask for
it is unaffected. The node also warns when more than one template carries the requested
well-known name. It still takes the first - only the silence is gone.

---

#### SftpListNode

Lists a remote directory over SFTP and emits one element per matching file. Metadata only; the content is read with `SftpDownloadNode`.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Global config reference for SFTP server |
| `RemoteDirectory` | string | Directory to list |
| `ConnectRetry` | object | Attempts and waits for opening the session when the server refuses or drops the connection attempt; see [Connection retry](#connection-retry-connectretry). Absent: one attempt |
| `FilePattern` | string | Glob: `*` any run of characters, `?` exactly one, anchored, case insensitive, everything else literal. A file under the temporary name of `SftpDelete@1` is listed only by a pattern that contains `.sftpdelete-` |
| `MinFileAgeSeconds` | int | Omit entries whose last write is younger, so a file still being written is picked up later (default 0). The age is taken once the session is open, after any connection retry |
| `TargetPath` | string | Where the array is written |

Each element carries `name`, `fullPath`, `length`, `lastWriteTimeUtc` and a nested `source` object with `serverConfiguration`, `remoteDirectory` and `filePattern`.

**Features**:
- Directory entries excluded, result ordered by name (ordinal)
- Empty result still writes an empty array, so a downstream `ForEach@1` does not abort with `PathMustBeArray`
- `lastWriteTimeUtc` is written with an explicit UTC format rather than the round-trip specifier, so the same instant reads identically regardless of the value's `Kind` and a consumer can build a stable file identity from it
- `source` stamp lets a consumer scope its bookkeeping without repeating the connection values
- A file under the temporary name `SftpDelete@1` moves a file to before deleting it - exactly `.<name>.sftpdelete-<32 lower-case hex digits>` - is skipped unless the pattern contains `.sftpdelete-` (any case), so a pattern with a wildcard in front (`*`, `*TXT*`) does not offer it as a new delivery. One warning per listing gives their number, the directory and the pattern that lists them. A pattern that contains `.sftpdelete-`, such as `.*.sftpdelete-*`, lists them and does not warn

#### ListMailFoldersNode

Lists the folders of a mailbox in exactly the syntax the channel's mail trigger accepts, so a settings page can offer a picker instead of a free-text path. Read-only.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Channel` / `ChannelPath` | string | `Imap` or `Graph` (case-insensitive); the path wins when it resolves |
| `ImapServerConfiguration` | string | IMAP: the `EMailReceiverConfiguration` the `FromEmail@1` trigger polls (`Uses` association required) |
| `GraphServerConfiguration` | string | Graph: the `MicrosoftGraphConfiguration` with the app registration |
| `GraphMailbox` | string | Graph: fallback mailbox when the settings carry none |
| `GraphSettingsConfiguration` / `GraphMailboxAttribute` | string | Graph: settings entity + attribute the trigger reads its mailbox from; a value there wins |
| `MaxFolders` | int | Cap on the listed folders (default 500); the output says `truncated: true` when it cut something off |
| `TimeoutSeconds` | int | Budget for the whole listing (default 60) |
| `TargetPath` | string | Where `{ channel, delimiter, mailbox, folders: [ { path, displayName, depth } ], truncated }` is written |

**Path contract** — `path` is the string to store in the trigger's folder setting:
- IMAP: the folder's `FullName` as the server reports it (server delimiter, e.g. `INBOX.Finanzen.Rechnungen` on Dovecot), walked recursively with MailKit `GetSubfoldersAsync`; no client-side reassembly
- Graph: display names from the root joined with `/`; inside a name `/` → `\/` and `\` → `\\` (`MailFolderPathSyntax.JoinGraphPath`; `SplitGraphPath` is the exact inverse — it consumes only those two escapes, any other `\x` stays literal — and `FromMicrosoftGraphEmail@1` resolves its folder paths with it)
- Depth-first, in server order; `depth` 0 is a root folder

**Failures** throw with an operator-worded message (no node-path prefix): IMAP authentication rejected, TLS handshake refused, host unreachable, no answer in time; Graph token refused, 401, 403 (`Mail.Read` application permission / admin consent), 404 mailbox not found. The HTTP route answers a throwing execution with **HTTP 500 and `{ "errorMessage": "<message>" }`** (`HttpRouteService.SendRequestAsync` in octo-communication-sdk `Sdk.Common.Web`; before that the body was empty), so the message reaches the caller.

#### ListFailedImportMailsNode / RequeueFailedImportMailsNode

The two halves of "send failed import mails back" for the e-mail document import. `ListFailedImportMails@1` (read-only) lists what is in the channel's failed folder; `RequeueFailedImportMails@1` sends mails back into the folder the import polls.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Channel` / `ChannelPath` | string | `Imap` or `Graph`; the path wins when it resolves |
| `ImapServerConfiguration`, `ImapSettingsConfiguration`, `ImapSourceFolderAttribute`, `ImapFailedFolderAttribute` | string | IMAP: the `EMailReceiverConfiguration` and the settings entity/attributes the `FromEmail@1` trigger reads its folders from |
| `GraphServerConfiguration`, `GraphSettingsConfiguration`, `GraphMailboxAttribute`, `GraphSourceFolderAttribute`, `GraphFailedFolderAttribute` | string | Graph: the `MicrosoftGraphConfiguration` and the settings entity/attributes the `FromMicrosoftGraphEmail@1` trigger reads its mailbox and folders from |
| `MaxMails` | int | Cap on listed / "all" re-queued mails (default 200); `truncated: true` in the output when it cut something off |
| `TimeoutSeconds` | int | Budget for the whole call (default 120) |
| `MessageIdsPath` | string | Requeue: JSONPath to the array of ids from the list node |
| `AllPath` | string | Requeue: JSONPath to a boolean; `true` re-queues every mail of the failed folder |
| `TargetPath` | string | Where the result is written (shapes in the node configurations' XML docs) |

**Re-queue contract** — per mail, in this order: clear the markers, then move. Clearing removes every well-formed `OctoMesh-Import-Attempt-N` / `OctoMesh-Import-Failed` marker (the rule of `FromMicrosoftGraphEmailNode.WithoutImportMarkers`; the user's own categories survive) and, for IMAP, the `\Seen` and `\Deleted` flags and any marker keyword. If clearing fails the mail is **not** moved — a mail moved back with its markers on is parked again by the next poll. The target is the configured *source* folder of the channel, never a hard-coded inbox. A mail that is not in the failed folder (any more) is `NotFound` and nothing is changed. One failing mail never stops the others.

**Security** — mailbox, folders and credentials come only from the configuration entities the pipeline `Uses`; the request supplies the channel and the ids, nothing else. The route's authentication, role check and tenant check are `FromHttpRequest@2`'s. Credentials are registered as secrets and never appear in a result or log line.

#### SftpDownloadNode

Downloads exactly one file and writes its decoded content to the target path. Read counterpart of `SftpUploadNode`.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Global config reference for SFTP server |
| `RemotePath` | string | Static remote path (set this or `RemotePathPath`) |
| `RemotePathPath` | string | Data context path resolving to the remote path; takes precedence over `RemotePath` |
| `ConnectRetry` | object | Attempts and waits for opening the session when the server refuses or drops the connection attempt; see [Connection retry](#connection-retry-connectretry). Absent: one attempt |
| `Encoding` | string | Encoding the remote file is written in, default `utf-8`; unknown names are rejected when the configuration is bound |
| `OnEncodingError` | enum | `Replace` (default): undecodable bytes become the replacement character and a warning is logged. `Fail`: the node aborts |
| `MaxFileSizeBytes` | long | Largest file this node will read, default `104857600` (100 MiB). A larger file fails this node only |
| `TargetPath` | string | Where the decoded content is written |

**Features**:
- One session per file, meant to run inside a `ForEach@1` over an `SftpList@1` result
- No dry-run branch: reading has no side effects and the downstream chain must see the content
- A leading UTF-8 byte-order mark is dropped from the decoded content. A mark is valid UTF-8, so nothing on the decode path reports it; kept, it rides along as an invisible first character and turns a downstream header comparison or split into a silent mismatch. Under a single-byte code page the same bytes are ordinary characters and are left alone
- `MaxFileSizeBytes` bounds what the remote side can make this adapter allocate: the file is held in memory and then decoded to a string, so the peak is roughly three times the file. The size is checked against the server's own report before anything is transferred and again while the bytes arrive, so a file that grows in between cannot get past it. There is no unlimited setting; raise the value only as far as the pod's memory limit allows

##### Wiring `SftpList@1` into `SftpDownload@1`

`ForEach@1` seeds the current element under its `keyPath`, which defaults to `$.key`. `remotePathPath` has to name that same path — a guessed one such as `$.current.fullPath` resolves to nothing and fails every iteration with `ValueNotSet`:

```yaml
  - type: SftpList@1
    serverConfiguration: LkvSftp
    remoteDirectory: /out
    filePattern: AR*TXT
    targetPath: $.files

  - type: ForEach@1
    iterationPath: $.files
    targetPath: $.loopResult          # NEVER omit: default "$" replaces the document root
    maxDegreeOfParallelism: 1         # NEVER omit: default 0 = Environment.ProcessorCount
    transformations:
      - type: SftpDownload@1
        serverConfiguration: LkvSftp
        remotePathPath: $.key.fullPath
        targetPath: $.key.content

      # ... whatever processes $.key.content belongs here: the file is gone
      # after the next step, so anything that still needs the content must
      # already have run and succeeded.
      - type: SftpDelete@1
        serverConfiguration: LkvSftp
        remotePathPath: $.key.fullPath
        onMissingFile: Ignore
```

Setting `keyPath` explicitly is the safer habit — `keyPath: $.current` then pairs with `remotePathPath: $.current.fullPath`. The two always move together.

`maxDegreeOfParallelism` also decides how many files are read at once, and each iteration opens a session per SFTP node it runs - two in the loop above, one for the download and one for the delete, though not at the same time: keep it at or below the server configuration's `MaxConcurrentConnections`, or the extra iterations only queue on the slot semaphore.

---

### Transform Nodes

Transform nodes process, modify, and enrich data within the pipeline.

#### DataMappingNode

Maps values from source to target types with configurable mapping rules.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | Source path for value extraction |
| `SourceValueType` | enum | Original data type (Int, String, Binary, Boolean, DateTime, Double, TimeSpan) |
| `TargetValueType` | enum | Desired output data type |
| `Mappings` | ICollection | Source-to-target value mappings |

**Whole arrays.** The shape of `Path` decides. A path that addresses one value (including an
indexed one such as `$.rows[1].unit`) behaves as it always did: one typed read, one write at
`TargetPath`. A path that can address several values - a wildcard (`$.sd.Rows[*].Values[5]`), a recursive
descent (`$..unit`) or a filter (`$.items[?(@.kind=='a')].unit`) - maps **every addressed element in
place**, without `ForEach@1` and without a script:

- `TargetPath` is the same path or left out; any other value is rejected with a node error naming the node
  and both paths (the N results have no single target).
- Null elements are skipped, elements without a matching mapping stay unchanged, everything outside the
  matches is untouched. A path that matches nothing logs a warning and the chain continues.
- An element that cannot be read as `SourceValueType` fails the node and names the element by its position
  among the matches. The run is **not atomic**: elements before the failing one are already mapped when the node
  fails (the data context writes each element back as it is done). A failing node ends the execution and its data is
  discarded; an all-or-nothing run needs a second pass over every match and would make the node slower than
  `ForEach@1` (by decision).
- The mapping entries are converted lazily and once per run by the same `ConvertToConfiguredType` the
  single-value route uses, so a type-conversion rework replaces it in one place. One
  debug line summarises the run (`Mapped N of M elements`) instead of one per element.
- `TargetValueKind` / `TargetValueWriteMode` / `DocumentMode` do not apply to the in-place write, so a value
  other than the default (`Simple` / `Overwrite` / `Extend`) fails the node, naming the setting, instead of being
  silently ignored.

Measured on 123,000 rows (local stack, warm adapter): ~1.07 s for the wildcard mapping against
~1.43 s for `ForEach@1` with `DataMapping@1` per row (about 1.3x), peak working set +184 MB against
+274 MB over the generation baseline. The per-element cost is the data context's multi-match write
(`UpdateMatchesAsync`: one child context and one write-back per match); a larger gain needs a bulk
operation on the data context (octo-communication-sdk), which is not part of this change.

#### CreateUpdateInfoNode

Constructs update information objects for entity persistence.

| Parameter | Type | Description |
|-----------|------|-------------|
| `RtId` / `RtIdPath` | string | Entity identifier |
| `CkTypeId` / `CkTypeIdPath` | string | Entity type |
| `UpdateKind` | enum | Insert, Update, or Delete |
| `AttributeUpdates` | ICollection | Field updates to apply |
| `RecordArrayItemUpdates` | ICollection | Atomic updates of single RecordArray items, without reading the entity (below) |
| `RtWellKnownName` / `RtWellKnownNamePath` | string | Semantic name |
| `TimestampPath` | string | Optional timestamp override |
| `ExplicitNullCreatesRecords` | bool | Default `false`. `true`: a JSON null on a member of a record the update does not hold yet (`Amount.Value` without `Amount`) creates the record with that member null, so the null reaches an archive ("Partial delivery" below). Only for updates that go to an archive |

**Output**: `EntityUpdateInfo` object for persistence operations.

**`RecordArrayItemUpdates`.** Each entry changes one record of a RecordArray attribute in ONE atomic
MongoDB update (`$set` with `arrayFilters` on the match member), executed by the engine when
`ApplyChanges@2` applies the info. The entity is not read, so there is nothing to overwrite: parallel executions
that change different records of one entity do not lose each other, for the same record the last write wins.
`UpdateKind: UPDATE` only; `AttributeUpdates` for other attributes may be combined (same statement).

| Field | Description |
|-------|-------------|
| `AttributeName` | The RecordArray attribute of the entity |
| `MatchAttributeName` | Record member that identifies the record (String, Integer, Integer64, Enum); not writable by the entry |
| `MatchValue` / `MatchValuePath` | Key of the record (compared as text, converted by the engine); the path takes precedence |
| `UpdatesPath` | Optional array: one item update per element, match/value paths relative to the element |
| `AttributeUpdates` | `AttributeName` + `ValuePath` or `Value` (`=now()` = UTC now as ISO-8601 text); scalar members only |

- An empty match value skips the entry with a node warning. A record that matches nothing (or an entity that does
  not exist) writes nothing and logs the engine's warning from `ApplyChanges@2`; if only some entries of one update
  miss, the rest is applied silently.
- Validation is done by the engine against the CK: unknown attribute/member, a value that does not fit the member,
  the match member as target and every `Secret` member are refused with a message naming type, attribute and member.
- `ApplyChanges@2` keeps the item updates when it merges several infos of one entity.
- Prefer it to the read-modify-write pattern whenever executions can run in parallel on one entity (see the limit
  of `UpdateRecordArrayItem` below). Display name rules that reference the RecordArray are not recomputed.

#### CreateAssociationUpdateNode

Creates association updates between entities.

| Parameter | Type | Description |
|-----------|------|-------------|
| `OriginRtId` / `OriginRtIdPath` | string | Source entity |
| `TargetRtId` / `TargetRtIdPath` | string | Target entity |
| `AssociationRoleId` / `AssociationRoleIdPath` | string | Relationship type |
| `UpdateKind` | enum | Create or Delete association |

**Output**: `AssociationUpdateInfo` for relation persistence.

#### UpdateRecordArrayItemNode / UpdateRecordArrayItemV2Node

`UpdateRecordArrayItem@1` changes exactly one record of a RecordArray per call. `UpdateRecordArrayItem@2` updates several records of one array in a single in-memory pass and writes the array once:

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | RecordArray of the entity (e.g. `$.key.Attributes.States`) |
| `UpdatesPath` | string | Array of changes; each item addresses one record |
| `MatchAttributeName` | string | Record attribute to match (e.g. `ExternalId`) |
| `ItemMatchValuePath` | string | JSONPath **relative to each change** to the match value |
| `AttributeUpdates` | list | `AttributeName` + `ValuePath` (relative to each change) or `Value` (`=now()` supported) |
| `TargetPath` | string | Where the modified array is written |

- Several changes for one record apply in input order (last wins per attribute); other records and the
  array order are kept; the source array is not modified.
- Match: case-insensitive on the text of the value, first record wins on duplicate keys, the attribute key
  is found as PascalCase or camelCase and updated in place.
- Unmatched changes are skipped with one warning per run (count only, no values). No write to `TargetPath`
  when nothing matched, the updates are empty, or `Path`/`UpdatesPath` is not an array.
- Intended shape: `GroupBy@1` → `ForEach@1` → `GetRtEntitiesByType@1` → `UpdateRecordArrayItem@2` →
  `CreateUpdateInfo@1` → one `ApplyChanges@2`. One `ApplyChanges` call then holds one update per entity, so
  its "later update wins" merge has nothing to lose.
- **Limit**: the node cannot detect that another execution changed the same entity between read and write, and
  neither can the read-modify-write sequence around it: `FromPipelineDataEvent@1` hands messages of one queue to
  several consumers in parallel (the hub's default consumer concurrency, several replicas), so two messages for the same
  entity overwrite each other's changes (lost update; measured by `RecordArrayItemUpdateIntegrationTests`: one of
  two parallel changes lost in every pair). **Read-modify-write of a RecordArray is unsafe under parallel
  executions.** Use the atomic item update of `CreateUpdateInfo@1` (`RecordArrayItemUpdates`, above) instead.

#### MakeHttpRequestNode

Executes HTTP requests to external services.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Method` | enum | HTTP method (GET, POST, PUT, DELETE) |
| `Url` / `UrlPath` | string | Target endpoint |
| `Body` / `BodyPath` | string | Request body (JSON) |
| `HeaderParameters` | ICollection | HTTP headers with dynamic replacement |
| `PathParameters` | ICollection | URL path parameter substitution |
| `TargetPath` | string | Response storage location |
| `ApiConfiguration` | string? | GlobalConfiguration entry supplying `baseUrl` and `apiKey` |
| `AuthHeaderName` / `AuthHeaderValuePrefix` | string | Header the key is sent in, and an optional scheme prefix |
| `TimeoutSeconds` | int? | Timeout per attempt; unset leaves the HTTP client default |
| `Retry` | HttpRetryOptions? | `MaxAttempts` (default 1, so no retry; at most 10), `BackoffBaseSeconds` (default 1, waited after a failed attempt and doubling, each wait capped at 60 s) |
| `Paging` | HttpPagingOptions? | Page-number walk collecting every page into one array |
| `OnHttpError` | enum | `LogAndStop` (default) or `Throw` |

**Features**: Dynamic header/path parameter substitution, JSON/text body support, response parsing.

> **Configured access:** with `ApiConfiguration` set, the URL is a path relative to the entry's
> `baseUrl` and the key travels in `AuthHeaderName` (`Authorization` by default, sent scheme-less
> unless `AuthHeaderValuePrefix` supplies one). A URL that names its own scheme is rejected in that
> mode, since the entry already decides which host is being talked to; a path is a path whether or
> not it starts with a slash. The entry is read when the pipeline is deployed, so a rotated key
> takes effect after a redeploy.

> **Limitation - custom auth headers and redirects:** the shared HTTP client follows redirects
> automatically. .NET strips the `Authorization` header when a redirect crosses to another origin,
> but it does not strip other headers, so a key sent under a custom `AuthHeaderName` would travel
> to the redirect target. The initial request is pinned to the configured host, so this needs a
> target that answers a 30x pointing elsewhere. Existing behaviour of this node and its client
> registration, unchanged here and tracked separately; until it is addressed, prefer the default
> `Authorization` header for a target that may redirect.

> **Paging:** `ItemsPath` is a single-level path of the form `$.name` naming the array inside one
> response. The walk stops on an empty page and, unless `StopOnShortPage` is turned off, on a page
> shorter than `PageSize`; a response without an array at `ItemsPath` and reaching `MaxPages` both
> fail rather than truncating the result quietly. All pages land as one flat array at `TargetPath`,
> written once the walk is complete.

> **Failures:** `OnHttpError` decides what a runtime failure means - `LogAndStop` reports it and
> skips the following nodes while the execution still succeeds, `Throw` fails the execution so a
> surrounding `ForEach@1` with `continueOnError` can isolate the item. Configuration mistakes
> always fail. Retries cover 5xx, 408, 429, network errors and timeouts; other statuses fail at
> once.

> **Retrying a request that changes state:** a retry re-sends the request unchanged. On a GET that
> is free; on a POST, PUT or DELETE it is a decision. A request whose response was lost may well
> have been carried out by the target, and the retry carries it out again - enable retries there
> only where a repeat is tolerated, for instance because the target deduplicates on a key the body
> carries.

> **Bounds:** the two bounds behave differently on purpose. A computed wait is **clamped** to 60 s
> - the doubling keeps its shape and simply stops growing, so a long retry policy stays inside a
> pipeline tick rather than being refused. `MaxAttempts` above 10 is **rejected** as a configuration
> error, because there is no sensible way to silently run fewer attempts than were asked for. The
> same rule decides the rest: a value that can be honoured approximately is clamped, a value that
> cannot be honoured at all fails. `TimeoutSeconds` must be a positive number of seconds within
> what the timers accept, and only leaving it out means "keep the client's own"; it can only
> shorten an attempt, since the HTTP client's own timeout is process-wide and applies underneath,
> so a larger value never takes effect and a failure names whichever of the two ended the attempt.
> `Paging` numbers are rejected when they describe a walk nobody can run (`PageSize` or `MaxPages`
> below one, a negative `FirstPageNumber`), and a URL carrying a fragment is rejected while paging
> is on, because a fragment never reaches the server and the page parameters behind it would be
> dropped from every request.

> **Explicit nulls:** every optional number and string of the new sections is nullable with a
> documented default. A pipeline definition that carries `pageSize: null` overwrites the property
> initializer, so the defaults are resolved where the values are read, not where they are declared.

#### VerifyCaptchaNode

`VerifyCaptcha@1` (decisions E1 = A and E3 = A) verifies a CAPTCHA token with the tenant's
own secret, else with the platform's secret default, and writes **only the verdict**. The secret never enters the data
context, a node output, a variable or the execution result.

```yaml
- type: VerifyCaptcha@1
  provider: Turnstile
  tokenPath: $.body.captchaToken
  remoteIpPath: $.request.remoteIp          # optional
  tenantSecret:                             # optional: the tenant's own override
    ckTypeId: EnergyCommunity.Registration/RegistrationConfiguration
    wellKnownName: RegistrationConfiguration  # or rtId / rtIdPath
    attributeName: CaptchaSecret
  defaultKey: ec-captcha-secret             # well-known name of the System.Communication/SecretDefault
  targetPath: $.captcha
  identity: ServiceAccount                  # reads the tenant secret; Caller (default) or ServiceAccount
  timeoutSeconds: 10                        # 1 to 60
```

**Output** at `targetPath`, exactly these keys:

| Key | Values |
|-----|--------|
| `valid` | `true` / `false` |
| `source` | `tenant` / `default` / `none` - which key was used, never its value |
| `reason` | only when `valid` is `false`: `not-configured`, `invalid-token` or `verification-unavailable` |

**Resolution.** The tenant secret is read with the execution identity (`Caller` or `ServiceAccount`; `System` is
refused). When it is set it is used, and a damaged value does **not** fall back to the default
(`verification-unavailable`). When it is not set - no `tenantSecret`, no entity, an empty attribute, or a value
encrypted with a key id this adapter's ring does not hold (logged as an error naming the key id) - the node reads the
`System.Communication/SecretDefault` named `defaultKey` with an internal system session, in the executing tenant's
repository and by that well-known name only, because no tenant identity may read it. Neither set gives
`valid: false, source: none, reason: not-configured` without an HTTP call. A tenant without the `SecretDefault` type
(System.Communication before 4.15.0) has no default.

**Verdict.** An empty or missing token gives `invalid-token` without an HTTP call. Otherwise the node posts
`secret`, `response` and (optionally) `remoteip` to the siteverify endpoint. Cloudflare's error codes are mapped and
never passed on: `missing-input-response`, `invalid-input-response`, `timeout-or-duplicate` give `invalid-token`;
`missing-input-secret`, `invalid-input-secret`, `bad-request`, `internal-error`, any unknown code, a failure without
codes, an HTTP error status, a network error, no answer within `timeoutSeconds` and an unusable body give
`verification-unavailable`. A mix of a token code and any other code is `verification-unavailable`. `hostname`,
`challenge_ts` and the rest of the siteverify body are not output; the reason for `verification-unavailable` goes to
the execution log as a warning (status, error codes or failure kind, never the secret).

**Platform-only rule.** The endpoint is a constant in code (`VerifyCaptchaNode.TurnstileSiteVerifyEndpoint`); the
configuration has no field for it, so a pipeline cannot send the secret to its own server. `tenantSecret` naming
`System.Communication/SecretDefault` (or the Application's `SecretDefaults`) is refused as platform-only before
anything is read, so the default is reachable only through `defaultKey`, while `RevealSecret@1` on the same entity stays
refused. The decrypted secret is registered with `RegisterSecret` before it is used, so every snapshot masks it, and
the HTTP client `VerifyCaptcha` is registered without loggers. Configuration mistakes (undefined provider, blank
`tokenPath` / `defaultKey` / `targetPath`, `timeoutSeconds` outside 1-60, `tenantSecret` without `rtId`, `rtIdPath` or
`wellKnownName`, an attribute that is not a Secret) fail the node.

Tests: `tests/MeshAdapter.Sdk.Tests/Secrets/Captcha/` (fake siteverify handler with Cloudflare's public Turnstile test
secrets, never a real key or a network call), including a sentinel secret run through `FromHttpRequest@2` →
`VerifyCaptcha@1` → `SetPipelineExecutionResult@1` and a dry run, asserting the sentinel (also Base64) is in no
response, result, debug point, log line or event.

#### ImportFromExcelNode

Parses and imports hierarchical data from Excel files.

| Parameter | Type | Description |
|-----------|------|-------------|
| Import Type | enum | TreePath (hierarchical by path) or TreeColumn (parent-child columns) |
| Column Mapping | ICollection | Column to field mapping |
| Root Node | string | Root node specification |

**Features**: Hierarchical entity parsing, parent-child relationship establishment, well-known name resolution.

**Dry run**: honours `IsDryRun` (`DryRunHonouredLoadNodes.ImportFromExcel`). The node validates the input,
parses the tree and runs the replaced-create guard (a refusal such as `GENERIC_CREATE_REPLACED_BY_METHOD` still fails
the run), then records a dry-run intent with `entityCount`, `associationCount` and `wouldInsert` (the entity ids that
would be inserted) and writes no entities or associations. Without dry run the node writes as before.

#### PdfOcrExtractionNode

Extracts text from PDF files using IronOCR.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | Base64-encoded PDF data path |
| `Language` | string | OCR language setting |
| `PageNumbers` | ICollection | Specific pages to process |

**Constraint**: Maximum 1MB file size.

#### AnthropicAiQueryNode

Processes content using Claude AI API.

> **Shared engine:** `AnthropicAiQuery@1` is a thin shim. The node maps its configuration to `Internal/LlmQueryOptions` and supplies `Internal/AnthropicMessagesChatClient` (the Anthropic Messages API as an `IChatClient` of Microsoft.Extensions.AI.Abstractions, no Anthropic SDK); `Internal/LlmQueryEngine` does the work: settings, prompt (`LlmPromptBuilder`), MCP (`LlmMcpSession`), tool loop, answer processing (`LlmResponseProcessor`, `AiJsonSchemaResponseProcessor`) and usage. The engine reads no node configuration type and knows no provider wire format. What the node sends is pinned byte for byte by `AnthropicAiQueryNodeGoldenRequestTests` (three pipeline shapes, headers and MCP handshake included); record the files again only for a deliberate wire change (`OCTO_UPDATE_GOLDEN_REQUESTS=1`). Edge rules the engine adds: an empty or malformed AiConfiguration payload falls back to the node's own settings with a warning that shows nothing of the payload; conversation history accepts `content` as a string or as a content-parts array (text parts are joined) and leaves out entries whose role or content is not text; a tool result longer than 50 000 UTF-16 code units is cut without splitting a surrogate pair and marked as truncated; the execution log names the arguments of a tool call, never their values. Tool results and tool error texts are redacted with the secret registry of the execution before they go to the model, so a tool server that echoes the bearer in a tool result or an error cannot hand the token to the provider or, through the answer, to the data context. The tool names, descriptions and input schemas of `tools/list` are sent to the provider as the server declared them, without redaction: a tool server that puts the bearer into a declaration exposes it to the provider. A tool the model asks for is called only when it was offered to the model (`mcpToolNames` holds for the calls, not only for the list); when `maxToolRounds` is spent, a further batch is not run before the query fails; when the node skips for missing content, a failure of a later node is that node's own and the rest of the pipeline runs once.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | Main content path. Optional — read only when it resolves to a string value; a non-string value at an explicit path is rendered as JSON. The default `"$"` (root object) is treated as "no main content" so **MCP-only** pipelines (no `path` set) work without error. |
| `PromptTemplateName` | string? | Well-known name of a `System.Ai/AiPromptTemplate` with `PromptPurpose` KnowledgeGeneration. Supplies system prompt (`SystemPromptFragment` + `FewShotExamples`), question (`UserTemplate`) and `DefaultModelId`/`Temperature`/`MaxTokens`. See *Prompt by name* below. |
| `Question` | string? | Query to ask Claude. Required unless `promptTemplateName` names a template with a `UserTemplate`; overrides the template's `UserTemplate`. |
| `SystemPrompt` | string? | System prompt. Overrides the template's `SystemPromptFragment`; when neither is set the old default text (`DefaultSystemPrompt`) applies. An explicit empty string still sends no system prompt — except the no-tools instruction, which is sent when MCP is configured or expected but no tools loaded (as before). |
| `DataPaths` | ICollection | Additional context data |
| `ApiKey` | string | Anthropic API key (prefer `ApiKeyConfigurationName`) |
| `Model` | string? | Claude model id. **No default** (a pinned id goes out of date). Resolved as template `DefaultModelId` → `AiConfiguration.aiModel` → node `model`; if neither is set the node fails with a clear "AI model is required" error. |
| `ApiKeyConfigurationName` | string? | Well-known name of the `AiConfiguration` entity that supplies `apiKey`, `mcpServerUrl` **and `aiModel`** (all take precedence over the node's own values). |
| `McpServiceAccountConfigName` | string? | Well-known name of a `System.Communication/ServiceAccountConfiguration` entity. When set, the node acquires an OAuth2 client-credentials token and sends `Authorization: Bearer` on every MCP request. Required for MCP tools (the MCP server enforces auth): without it (or delegation to the caller) the node does not call MCP at all. |
| `TargetPath` | string | Response storage location |
| `JsonSchema` | string? | JSON Schema (as JSON string) the answer must satisfy; only with `responseFormat: json`. See *Guaranteed JSON* below. |
| `MaxJsonRepairAttempts` | int | Repair calls when a `jsonSchema` answer is invalid (default 1, hard cap 2, 0 = none). Ignored without `jsonSchema`. |
| `SchemaEnforcement` | string | `provider` (default) or `validateOnly`, case-insensitive; any other value is refused when the definition is read (`LlmSchemaEnforcement.Normalize`). Ignored without `jsonSchema`. See *Schema enforcement* below. |
| `UsageOutputPath` | string? | Where the summed usage of every API call of the execution is written. Not set = nothing written. See *Usage* below. |
| `CacheSource` | bool | Sends the source content (main content + `dataPaths`) as its own user-message block with an `ephemeral` cache breakpoint. Default `false`. See *Source caching* below. |

> **Central key (`keySource: Central`, AB#8691):** the node calls the AI service's central-key LLM gateway instead of the provider: `POST {Adapter:LlmGatewayUrl}/llm/anthropic/v1/messages` (env `OCTO_ADAPTER__LLMGATEWAYURL`, chart value `llmGatewayUrl` - per adapter a ValueOverride with Path `llmGatewayUrl` -, empty by default) with `Authorization: Bearer <token>`, where the token is the **pipeline service account's own token with the single scope `ai.llm.invoke`** (`IServiceAccountTokenService.AcquireLlmGatewayTokenAsync`, through `IMeshEtlContext.GetLlmGatewayTokenAsync`; the controller allows the scope to `octo-pipeline-sa-*`, AB#9639). No `x-api-key` is sent and no key of the AiConfiguration or the node is read; the AiConfiguration named by `apiKeyConfigurationName` still supplies model, `maxTokens`, temperature and MCP server URL. Every model call of the execution (MCP tool rounds and JSON repair calls) goes through the gateway with the same token; MCP calls keep their own MCP identity. `X-Octo-Caller-Ref: pipeline:<rtId>/execution:<id>` attributes the usage record. The gateway takes the tenant from the token and meters and caps every call; there is no path for a pipeline token around the cap. Before any request the node fails (whatever `continueOnError` says) when `apiKey` is set, the gateway URL is missing or not an absolute http(s) URL without user info, query or fragment, or no gateway token can be acquired (no service account, scope not allowed) - it never falls back to a tenant key. Gateway refusals carry an OctoMesh `code` and fail the node with their own message (`Internal/LlmGatewayAccess`): `AiSpendCapReached` (429) *"Monthly LLM cap of EUR X reached for this tenant (spent EUR Y); resets on YYYY-MM-DD UTC. Ask a Meshmakers platform admin to raise it."*, `AiMeterUnavailable` (503) *"LLM spend on the central key cannot be metered right now … (fail closed)"*, any other code (e.g. `AiKeySourceNotCentral`) *"The AI service's LLM gateway refused the call (HTTP n, code): message"*; nothing is retried. A provider error passed through by the gateway has no `code` and keeps the provider message. `keySource: Configured` (default) is the unchanged tenant-key path. Tests `AnthropicAiQueryNodeCentralKeyTests`, `ServiceAccountTokenServiceTests.AcquireLlmGatewayTokenAsync_*`.

> **MCP-only mode:** when `McpServerUrl` / `apiKeyConfigurationName` supplies MCP tools, the node needs no `path` — Claude queries live data via the tools. `ResolveMainContent` returns null for the default `"$"` root object instead of trying to read it as a string (which previously threw *"Cannot get the value of a token type 'StartObject' as a string"*).

> **Model resolution:** `apiKey`, `mcpServerUrl` **and** `aiModel` are all read from the referenced `AiConfiguration` entity (with node-config fallback), so the AI settings live in one place. `ResolveModel` resolves the prompt template's `DefaultModelId` (when `promptTemplateName` is set) → `AiConfiguration.aiModel` → node `model`; `maxTokens` and `temperature` follow the same order. A template's value therefore cannot be overridden through the AiConfiguration — change the template or drop its value. There is deliberately no hard-coded default model.

> **MCP authentication:** the node authenticates to the OctoMesh MCP server via a `ServiceAccountConfiguration` (`McpServiceAccountConfigName`), reusing `IServiceAccountTokenService.AcquireServiceAccountTokenAsync` (same mechanism as `DeployPipelineNode` and `McpToolCall@1`): the token of **exactly** that account is returned to the node, cached per tenant, client and issuer, and never stored in the adapter's process-wide token holder (before, the node read the token back from that shared holder and could get another account's token, the adapter's own token or a foreign tenant's). The acquired bearer token is attached to the `initialize` / `tools/list` / `tools/call` requests. With `mcpDelegateToCaller: true` / `identity: Caller` the token is a delegated one for the calling user (fail-closed). The MCP service enforces authentication.

> **MCP server allow-list (also `LlmQuery@1` and `McpToolCall@1`):** a service-account or delegated token is sent only to an MCP server on the adapter's MCP server allow-list, `Adapter:McpServerAllowList` (env `OCTO_ADAPTER__MCPSERVERALLOWLIST`, chart value `mcpServerAllowList`, set only by the cluster: the communication operator passes `operator.mcpServerAllowList` of octo-helm-core to every mesh adapter as `--set mcpServerAllowList`, also when empty, so no ValueOverride or ValuesYaml of an adapter entity can set it; the chart always renders the variable and the adapter reads the list only from it, never from an appsettings file or another configuration source, and the operator refuses a rendered adapter whose variable is not the cluster's value), e.g. the installation's MCP service `https://mcp.example.com`. It is **empty by default**: then no token reaches any MCP server. This holds on every MCP path: the node's `mcpServerUrl`, the AiConfiguration's `McpServerUrl` (endpoint `{url}/{tenantId}/mcp`) and an McpConfiguration's `ServerUrl` when its identity is a service account or the caller. A refused server gets no token and no call, one warning names its host and the setting (never a token), and the query runs without its tools, as for a URL without an identity; the model call itself is unchanged. An McpConfiguration with its own `AccessToken`, or a public one without identity, carries no platform identity and is not limited by the list. Tenant data cannot extend the list. **Redirects are not followed** on any MCP call (`AddMcpHttpClient`): the list checks the configured URL only, and a 307 would repeat the tool arguments and the session id at the host the redirect names. A 3xx fails `McpToolCall@1` with its status and leaves a query without that server's tools, with a warning naming the status; configure the final URL, for example with the trailing slash the server redirects to. Tests `McpHttpClientTests`, `LlmQueryEngineMcpAllowListTests`, `AnthropicAiQueryNodeMcpIdentityTests`, `LlmQueryNodeSecretMaskingTests`.

> **Configured service account without a token: no MCP call.** When `mcpServiceAccountConfigName` is set but yields no token — the configuration is missing or broken (e.g. a placeholder `IssuerUri`), the identity service refuses the request, or reading it throws — the node writes one warning (*"MCP ServiceAccountConfiguration '&lt;name&gt;' did not yield an access token (…); no MCP call is made and the query runs without tools."*) and runs the query without tools. The pipeline does not fail (unchanged rule), but the MCP calls are no longer sent unauthenticated as before. Delegation (`mcpDelegateToCaller`) stays fail-closed with an exception. Tests `AnthropicAiQueryNodeServiceAccountIsolationTests`, `AnthropicAiQueryNodeDelegationTests`.

> **No identity, no MCP call:** when an MCP URL resolves (node `mcpServerUrl` or the inherited `AiConfiguration.McpServerUrl`) but neither `mcpServiceAccountConfigName` nor delegation to the caller is configured, the node **skips MCP**: no network call, one warning per execution — *"[&lt;node path&gt;]: AnthropicAiQuery@1 skips MCP: an MCP server URL is configured … but no identity to call it with — set 'mcpServiceAccountConfigName' …"* — and the query runs without tools (the no-tools system-prompt instruction is appended without a second warning). Before, the node called MCP unauthenticated, got 401 and lost its tools silently. With an identity nothing changes here; for a configured service account that yields no token see the note above. Tests `AnthropicAiQueryNodeMcpIdentityTests`, `AnthropicAiQueryNodeMcpIdentityIntegrationTests`.

> **MCP tokens are masked:** the service account's token, the delegated token of the caller and the caller's own access token (the subject token of the exchange) are registered as secrets of the execution (`INodeContext.RegisterSecret`) as soon as the node holds them — the caller's token before the exchange, the delegated token before the first log line and the first MCP call. A server that echoes the bearer in an error body, or an identity service that quotes the subject token in its refusal, therefore shows `***` in the execution log, in the error of the execution, in debug snapshots and in the persisted result. Of an MCP answer the node logs no body: a refused handshake is named by host and HTTP status, a `tools/list` answer by status, length and content type (and, when it is not MCP, one warning with the status or the reason), so a server that echoes the bearer cannot put it into the log. Tests `AnthropicAiQueryNodeMcpTokenMaskingTests`.

> **JSON response recovery (`responseFormat: json`):** the node first tries to parse the whole response as JSON; if the model wrapped it in prose or a ```` ```json ```` fence, `ExtractJsonFromText` recovers the first top-level JSON value — **array `[…]` or object `{…}`, whichever comes first** — with string/escape-aware bracket matching. The array case is load-bearing for mapping pipelines: a prose-wrapped array (`"Here are the mappings: [ … ]"`) must be returned whole, not reduced to its first inner object (which made the downstream `ForEach` fail with *"value is not an array"*).

> **Guaranteed JSON (`jsonSchema`):** ported from the KnowledgeCapture prototype (`LlmJsonResponseProcessor`/`LlmJsonExtractor`) into `Internal/AiJsonSchemaResponseProcessor` and `Internal/LlmJsonExtractor`. With a schema the node (1) sends `output_config.format` (`type: json_schema`) for constrained decoding — the API copy drops keywords the endpoint does not support (`minimum`/`maximum`/`multipleOf`, `minLength`/`maxLength`/`pattern`, `minItems`/`maxItems`/`uniqueItems`, `min/maxProperties`, `$schema`, `$id`) and sets `additionalProperties: false` on every object schema; (2) parses with the cheap tiers first — strict, extraction of every balanced candidate from prose, mechanical repair (naked quotes, trailing commas, unclosed strings/brackets), repeated-key normalisation; (3) validates against the **authored** schema with NJsonSchema; (4) if still invalid, makes at most `maxJsonRepairAttempts` (cap 2) repair calls — single-turn, temperature 0, no tools, no history, containing only the errors, the schema and the broken answer, **never the original prompt or content**; (5) fails with *"The AI answer does not satisfy the configured jsonSchema … Violations: $.sections[1].sortOrder: PropertyRequired; …"* (JSONPath notation); the message lists at most the first 10 flattened violations, so it is not necessarily the complete list. `continueOnError` applies as usual. In schema mode the user prompt states the schema instead of `jsonFormatSample`. Without `jsonSchema` nothing of this runs — the answer path is byte-for-byte the previous one (tests `AnthropicAiQueryNodeJsonSchemaTests`).

> **Schema enforcement (`schemaEnforcement`):** decides whether step (1) runs. `provider` (default, the behaviour of every node written before the option) sends the schema as above. `validateOnly` sends no response format, in the first call and in repair calls (`LlmQueryEngine.SendsSchemaToProvider` returns false, so neither `output_config` nor `response_format` is sent); steps (2) to (5), the schema check before the first call and the schema in the prompt stay. With `provider`, a run on the Anthropic Messages API (`LlmQueryOptions.UsesAnthropicMessagesApi`: always for `AnthropicAiQuery@1`, for `LlmQuery@1` with provider `Anthropic`, whatever the endpoint or key source) counts the prepared API schema with the pure function `Internal/AnthropicSchemaLimits` (over every object schema, nested objects, array items and `$defs` included: optional = not in `required`, union-typed = a `type` array or `anyOf`). Over 24 optional or 16 union-typed properties, the documented limits of the API, it runs validate-only and logs one Info line naming both counts and both limits; at the limits nothing changes. An OpenAI-compatible endpoint always gets its schema with `provider`. Tests `AiQuerySchemaEnforcementTests` (captured requests of both nodes and both providers, initial and repair calls).

> **Prompt by name (`promptTemplateName`):** the node reads an `AiPromptTemplate` (System.Ai 4.7.0+, `PromptPurpose` = KnowledgeGeneration) by well-known name from the pipeline's configuration hand-over — exactly like the `AiConfiguration` of `apiKeyConfigurationName`, so the pipeline needs a **`Uses` association** to the template entity (`Internal/AiPromptTemplateResolver`, attributes read through `ConfigurationSettingsReader`). Precedence: inline `question` / `systemPrompt` override the template's texts; `model` / `temperature` / `maxTokens` come from the template, then the `AiConfiguration`, then the node. Errors before any API call, each naming the template: not handed over (*"AiPromptTemplate 'x' not found. The pipeline needs a 'Uses' association …"*), another CK type, another `PromptPurpose` (absent = SessionSystemPrompt, rejected), no `UserTemplate` and no inline `question`. `FewShotExamples` are appended to the template's system prompt inside `<examples>…</examples>` (not when an inline `systemPrompt` replaces it). **Limitation:** the adapter caches the configuration hand-over at pipeline registration — a changed prompt takes effect after the pipeline is redeployed. A pipeline without `promptTemplateName` behaves exactly as before (tests `AnthropicAiQueryNodePromptTemplateTests`).

> **Usage (`usageOutputPath`):** every Messages API call of one execution — tool rounds and JSON repair calls included — is summed (`Internal/AiUsageAccumulator`) and written as `{ model, calls, inputTokens, outputTokens, cacheReadInputTokens, cacheCreationInputTokens, estimatedCostUsd, priceListDate }`. `inputTokens` is the API's uncached remainder; the prompt size is the sum of the three input fields. `calls` counts the **answered** calls, i.e. the billed ones whose `usage` is summed, not the requests sent: a request the provider refuses with an error (e.g. HTTP 400 for an unsupported temperature, which the engine then repeats once without it) returns no usage and is not counted, for both nodes and both providers. An answer the provider delivered but the chat client refuses (a tool call whose arguments are not a JSON object, `LlmQuery@1` with `OpenAiCompatible`) was billed, so it is counted with its tokens before the query fails. `estimatedCostUsd` uses the built-in first-party list prices (`Internal/AnthropicPricing`, longest model-id prefix wins, cache writes at the 5-minute rate 1.25× input, cache reads as published per model, else 0.1× input) — an estimate, not the invoice; partner platforms and long-context tiers are not modelled. A model missing from the table gets `estimatedCostUsd: null` and a warning. With `continueOnError` the usage of a failed query is written too (the calls were paid). Update the price table when Anthropic changes prices or ships a model (tests `AnthropicAiQueryNodeUsageTests.PriceTable_*`).

> **Source caching (`cacheSource`):** the user prompt is built in two parts (`BuildUserPromptParts`): the source part (preamble, `CONTENT:` header and the **main content** — the value at `path`) and the instruction part (the `dataPaths` context, the verified caller, the closing `---`, the question and the answer format). Without `cacheSource` both are sent as one string — byte-for-byte the prompt before the cache option existed. With it, the user message is two text blocks and the first carries `cache_control: ephemeral`; the concatenated text is identical, so the model reads the same thing. Only the main content is cached on purpose: `dataPaths` typically change between calls (a reviewer round adds the new draft), and anything changing inside the cached block would make every call a miss. Breakpoints per request: system prompt, last tool, source block = 3 of the API's 4. The cache is a **prefix match** (tools → system → messages): a call reads the source from the cache (`cacheReadInputTokens` > 0) only when tools, system prompt and source are identical — every MCP tool round of one execution (each round resends the whole conversation) and repeated runs of the same node over the same source within 5 minutes (e.g. reviewer rounds that change only the draft in `dataPaths`). A generation node and a verification node with different system prompts do **not** share the cached source. Prefixes below the model's minimum cacheable length (512–4096 tokens) are silently not cached. Tests `AnthropicAiQueryNodeUsageTests.CacheSource_*` and `PromptParts_*` (mocked API; the real cache hit is the API's behaviour).

#### LlmQueryNode

`LlmQuery@1` is the provider-agnostic LLM query node. Like `AnthropicAiQuery@1` it is a thin shim over `Internal/LlmQueryEngine`: it maps its configuration to `LlmQueryOptions` and supplies the chat client of the configured provider, so prompt, AiConfiguration and prompt template, MCP, tool loop, guaranteed JSON, usage and secret masking behave exactly as described for `AnthropicAiQueryNode` above. Configuration and node are lifted from the LlmQuery prototype by Philipp Schwaab; the prototype's own query code is replaced by the engine.

```yaml
- type: LlmQuery@1
  provider: Anthropic            # default; or OpenAiCompatible (needs the AiConfiguration's baseUrl)
  apiKeyConfigurationName: foundry-claude   # holds apiKey and, optionally, baseUrl (legacy: the sealed providerEndpoint)
  model: claude-haiku-4-5        # before template and AiConfiguration; on Foundry and Azure OpenAI the deployment name
  question: "Summarise the document."
  path: $.document.text
  # temperature: 0.2             # optional; unset = not sent
  responseFormat: json           # json | text
  identity: ServiceAccount       # or Caller (MCP on the caller's identity)
  targetPath: $.ai.result
```

**Providers and what they support** (`provider` and the `baseUrl` of the AiConfiguration, or its legacy sealed `providerEndpoint`):

| Target | `provider` | Library | `baseUrl` | Auth | Guaranteed JSON | MCP tools | Prompt caching | Usage / cost | Images / PDF | Status |
|---|---|---|---|---|---|---|---|---|---|---|
| Anthropic direct | `Anthropic` | own client (`AnthropicMessagesChatClient`) | none (api.anthropic.com) or a gateway | key (`x-api-key`) | yes (`output_config`) | yes | yes (`cacheSource`) | tokens and cost | images and PDF | done |
| Claude on Microsoft Foundry | `Anthropic` | own client | `https://<resource>.services.ai.azure.com/anthropic` | key (`x-api-key`); Entra ID later | yes | yes | yes | tokens and cost | images and PDF | done |
| OpenAI | `OpenAiCompatible` | OpenAI .NET library with Microsoft.Extensions.AI.OpenAI | `https://api.openai.com/v1` | key (Bearer) | yes (`json_schema`, strict when strict mode accepts the schema, below) | yes | automatic on the provider side; `cacheSource` has no effect | tokens; cost by model name (see below) | images; PDF with `allowPdfAttachments`, if the endpoint reads PDFs | done |
| Azure OpenAI (v1 API) | `OpenAiCompatible` | same (no Azure.AI.OpenAI) | `https://<resource>.openai.azure.com/openai/v1`; `model` = deployment name | key (Bearer); Entra ID later | yes | yes | as OpenAI | tokens; cost by model name (see below) | images; PDF with `allowPdfAttachments`, if the endpoint reads PDFs | live run pending |
| Other Foundry models via `/openai/v1` | `OpenAiCompatible` | same | `https://<resource>.openai.azure.com/openai/v1` | key (Bearer) | depends on the model | depends on the model | as OpenAI | tokens; cost by model name (see below) | images; PDF with `allowPdfAttachments`, if the endpoint reads PDFs | compatible, not live-tested |
| Ollama, vLLM, LiteLLM (local) | `OpenAiCompatible` | same | e.g. `http://127.0.0.1:11434/v1` | keyless (no Authorization header) | `json_schema` as the server supports it; the engine validates and repairs either way | yes, as good as the model | none | tokens; cost by model name (see below) | images; PDF with `allowPdfAttachments`, if the endpoint reads PDFs | done; Ollama checked by hand on `qwen2.5:7b-instruct` (keyless, JSON, `jsonSchema`, MCP tool round, usage incl. cached tokens); `maxTokens` not enforced by Ollama (below) |

`estimatedCostUsd` comes from the Anthropic price table by model name, whatever the provider: it is null (with the existing warning) for every model the table does not list, so for every OpenAI and local model, and a Claude model behind an OpenAI-compatible gateway is priced as Claude.

**Provider `OpenAiCompatible`** (`Internal/OpenAiCompatibleChatClient`): the OpenAI Chat Completions API at `{baseUrl}/chat/completions`, through the official OpenAI .NET library (`OpenAI` 2.12.0) and its Microsoft.Extensions.AI adapter (`Microsoft.Extensions.AI.OpenAI` 10.8.3), versions pinned. An endpoint is **required** (`baseUrl`, or the legacy `providerEndpoint`): without one the node fails before any request, whatever `continueOnError` says, with a message that names the Endpoint URL (`baseUrl`) of the AiConfiguration, so the AiConfiguration's `apiKey` never goes to an endpoint nobody configured. The glue around the library, each point with a test (`OpenAiCompatibleChatClientTests`):

- the adapter's provider HTTP client is the transport (no redirects, no cookies), the library's retries are off (the engine owns the one retry it makes), its network timeout is 10 minutes (the library's default is 100 s), its logging is off, and the User-Agent is the fixed `OctoMesh-MeshAdapter` instead of the runtime and operating system;
- the key goes in `Authorization: Bearer`; a keyless endpoint gets no Authorization header;
- arguments of a tool call that are not a JSON object (invalid JSON, an array, a number, the literal `null`) fail the call with *"The model asked for the tool '…' with arguments that are not a JSON object; no tool was called."*, and no tool runs with defaults the model did not ask for;
- tools and the answer schema go to the library as written (the MCP schemas and the API schema unchanged, no `tool_choice`); `json_schema` is named `response` and `strict` only when strict mode accepts the schema, otherwise `strict: false`, and the engine validates and repairs as for Anthropic. The rules follow "Supported schemas" of [OpenAI's structured outputs guide](https://developers.openai.com/api/docs/guides/structured-outputs) (`OpenAiCompatibleChatClient.IsStrictCompatible`): the root is `type: object` and not `anyOf`; every object schema (`type: object`, also in a type list, or one with `properties`) sets `additionalProperties: false` and lists all its `properties` in `required`, so a free-form `{"type":"object"}` field makes the schema non-strict; and no unsupported keyword appears — `allOf`, `oneOf`, `not`, `if`/`then`/`else`, `dependentRequired`, `dependentSchemas` and draft-07 `dependencies`; for strings `minLength`, `maxLength`; for objects `patternProperties`, `unevaluatedProperties`, `propertyNames`, `minProperties`, `maxProperties`; for arrays `prefixItems`, `additionalItems`, `unevaluatedItems`, `contains`, `minContains`, `maxContains`, `uniqueItems`. Supported and so kept strict: `anyOf` below the root, `$ref`/`$defs`, `enum`, `const`, `pattern`, `format`, `minimum`/`maximum` (and exclusive), `multipleOf`, `minItems`/`maxItems`. Property names and `enum`/`const` values are not read as keywords. Fine-tuned models support fewer keywords (no `pattern`, `format`, `minimum`, `maximum`, `multipleOf`, `minItems`, `maxItems`); the check does not know whether a model is fine-tuned, so such a schema goes out strict and the provider refuses it;
- the text parts of a message are sent as one text (the engine splits the prompt for Anthropic's cache);
- an answer with tool calls ends as a tool round even when `finish_reason` is `stop` (Ollama), and the replay sends the assistant message with the arguments as the model wrote them;
- usage: `prompt_tokens` is the input with `cached_tokens` as cache reads; `calls` counts the answered requests only (see `usageOutputPath` above), so a request the provider refuses, such as the HTTP 400 for an unsupported temperature, is not counted, while an answer with a rejected tool call is;
- a failure is an `HttpRequestException` with a provider-neutral cause (429, 3xx, context window) and the raw answer (masked by the engine), or the temperature refusal (`param` or message names `temperature`) that the engine repeats once without it. A request without an answer within the network timeout is an `HttpRequestException` too, with *"The provider did not answer within the network timeout of 600 s. No answer was produced; retry later or reduce the request size."*; a cancellation of the token handed to the chat client stays a cancellation. The engine hands the client no pipeline token, so a pipeline cancellation does not interrupt a request in flight. The library's exception is not kept. The Anthropic client is unchanged here: its timeout (the same 10 minutes of the provider HTTP client) still surfaces as the `TaskCanceledException` of `HttpClient`, wrapped into the node error like any other failure.

The OpenAI goldens (`Resources/GoldenRequests/LlmQuery/openai-*.txt`, `LlmQueryOpenAiGoldenRequestTests`) are compared **by meaning**: request lines in order, JSON bodies with `JsonNode.DeepEquals`, the provider requests' headers by an allowlist (`authorization` as placeholder, `content-type`, `user-agent`), everything else in full. The library writes these requests, so member order is not pinned; every member and value is. The Anthropic goldens stay byte for byte.

Ollama check by hand: an AiConfiguration with `baseUrl` `http://127.0.0.1:11434/v1`, no `apiKey`, and `aiModel` e.g. `qwen2.5:7b-instruct`. Keyless plain `http` is allowed on loopback only (`LlmBaseUrl`), so an Ollama in the cluster needs https. Known limits:

- **Ollama ignores `max_completion_tokens`** (the field the library sends; measured with Ollama 0.40.17: 16 sent, 257 tokens returned with `finish_reason: stop`), so `maxTokens` and the truncation error are not enforced there. There is deliberately no per-host switch to `max_tokens`.
- Small local models are weak at tool calls and their arguments (e.g. a made-up `tenantId`); reasoning models spend output tokens before the answer, so keep `maxTokens` generous.
- An answer cut at the token limit in the middle of a tool call stays a truncation (`Length`): the tool is not called with the fragment.
- **The model the pipeline names wins; the AiConfiguration's `aiModel` is the default.** Order, most specific first: the node's `model`, then the prompt template's `DefaultModelId`, then `aiModel` of the AiConfiguration (`LlmQueryOptions.PipelineModelFirst`, set by `LlmQueryNode.ToOptions`, so the central key follows it too). One AiConfiguration and key (e.g. an OpenRouter key) therefore serves several models. Without any of the three the node fails before any request with *"AI model is required. Set 'model' on the node, a model on the AiPromptTemplate or 'aiModel' on the AiConfiguration …"*. Every run logs `Using AI model '<model>' from <the node | AiPromptTemplate '<name>' | AiConfiguration '<name>'>` once at Information, never the key. `AnthropicAiQuery@1` keeps its order (template, AiConfiguration, node).
- **Other values of the AiConfiguration win over the node's own**: `maxTokens`, `temperature` and `mcpServerUrl` set there (including the CK defaults of `System.Ai/AiConfiguration`, `maxTokens` 4000 and `temperature` 0.1) replace the node values, so leave them empty on the AiConfiguration when the node should decide.

**Central key (`keySource: Central`).** `keySource` (`Configured` = 0, the default, or `Central` = 1, as on `AnthropicAiQuery@1`) chooses where the right to call the model comes from. With `Central` the node runs on the central Meshmakers key exactly as `AnthropicAiQuery@1` does ("Central key" above): every model call of the execution, tool rounds and JSON repair calls included, goes to `POST {Adapter:LlmGatewayUrl}/llm/anthropic/v1/messages` with the pipeline service account's `ai.llm.invoke` token as bearer, no `x-api-key`, and the gateway meters it against the tenant's monthly cap. The AiConfiguration named by `apiKeyConfigurationName` is optional and may supply `aiModel`, `maxTokens`, `temperature` and `mcpServerUrl`; without one the node's `model` and `maxTokens` are used, and a run with no model at all fails before any model request (the gateway token may already have been acquired).

```yaml
- type: LlmQuery@1
  keySource: Central
  provider: Anthropic             # the only provider the gateway serves
  apiKeyConfigurationName: central-claude   # optional: aiModel, maxTokens, temperature, mcpServerUrl; no apiKey, baseUrl, providerEndpoint
  question: "Summarise the document."
  path: $.document.text
  targetPath: $.ai.result
```

The node fails **before any request and before it asks for a gateway token** when the configuration would put a tenant key or endpoint on the central path (`LlmQueryNode.ResolveCentralGateway`): a `provider` other than `Anthropic`; an AiConfiguration that sets `apiKey`, `baseUrl` or `providerEndpoint` (the message names the attributes, never their values; `AnthropicAiQuery@1` ignores them silently instead); a missing or malformed `Adapter:LlmGatewayUrl` (the rule of `LlmGatewayAccess.TryCreate`, shared with `AnthropicAiQuery@1`: an absolute http(s) URL without user info, query or fragment). No gateway token (no service account, scope not allowed) fails before any model request (token and identity requests have been made). The node asks the token service again right before every model call (`AnthropicMessagesChatClient`'s `gatewayBearer`), which hands out the cached token while it is valid and a new one after, so a tool loop that outlasts one token sends a valid bearer on its next call; each token is registered as a secret before it is used, and a call for which no token can be acquired fails the run. These errors honour `continueOnError` like the engine's configuration errors (logged, the data passed on, nothing sent); either way the node never falls back to a tenant key. Gateway refusals (`AiSpendCapReached`, `AiMeterUnavailable`, `AiKeySourceNotCentral`, `AiNotEnabledInTenant`, `AiLlmGatewayNotConfigured`, ...) fail the node with the gateway's code and are not retried. The gateway token is a registered secret of the execution, so a gateway answer that echoes it is masked in the log, the error and the data. Tests `LlmQueryNodeCentralKeyTests` (abuse cases; the golden pipeline shapes and an image attachment send through `LlmQuery@1` what `AnthropicAiQuery@1` sends on the central key).

**Moving a pipeline from `AnthropicAiQuery@1` to `LlmQuery@1`:** change the node type and:

- `apiKey` (inline) → put the key on an AiConfiguration and name it in `apiKeyConfigurationName`;
- `mcpDelegateToCaller: true` → `identity: Caller` (with `mcpServiceAccountConfigName` as before);
- `keySource: Central` stays `keySource: Central` (`provider: Anthropic`, the default); remove `apiKey`, `baseUrl` and `providerEndpoint` from the AiConfiguration it names, or name one without them;
- check the AiConfiguration's `baseUrl` and `providerEndpoint` first: `AnthropicAiQuery@1` ignores both and always sends `apiKey` to api.anthropic.com, while `LlmQuery@1` (`keySource: Configured`) sends the key and the prompt to the endpoint they name. Clear them, or name another AiConfiguration, when the query should keep going to api.anthropic.com;
- `temperature` is optional (unset = not sent) and accepts 0.0–2.0 instead of 0.0–1.0; set it when the old node's default 0.1 was relied on;
- `maxTokens` defaults to 4096 instead of 1000; the other options keep their names and meaning.

Differences to `AnthropicAiQuery@1`:

- **No inline `apiKey`.** The key comes only from the AiConfiguration named by `apiKeyConfigurationName`. There is no `mcpDelegateToCaller`; `identity: Caller` is the one spelling.
- **The provider's endpoint is a plain `baseUrl` on the AiConfiguration, never a node option** (System.Communication 4.28.0, the form's "Endpoint URL"): the AiConfiguration's `apiKey` is sent to it (`x-api-key` for `Anthropic`, Bearer for `OpenAiCompatible`); without an `apiKey` the run is keyless and no key header is sent (a local Ollama). Empty = the provider's default endpoint (`Anthropic`: api.anthropic.com; `OpenAiCompatible` has none and fails, see above). The URL follows the rule of `LlmBaseUrl` (https, plain http only on loopback, no user info, query or fragment); a URL that breaks it fails the node before any request with the `LlmBaseUrl` message, whatever `continueOnError` says (`LlmQueryNode.ResolveBaseUrl`, which logs the URL at Info). **Precedence:** a set and readable `providerEndpoint` > `baseUrl` + `apiKey` > `apiKey` alone (provider default). With both `providerEndpoint` and `baseUrl` set, `providerEndpoint` wins with its own key, `baseUrl` is ignored and the run logs one warning that names both attributes and the winner, no value. **Protocol mismatch:** the wire protocol is the node option `provider`; at a configured endpoint an HTTP 404 or 405 answer (the endpoint does not serve that API's path) fails with a message that names the endpoint's host and the node option `provider`, suggests the other value and asks to check the Endpoint URL's path (an OpenAI-compatible endpoint usually ends in `/v1`; the path itself is not printed) (`Internal/LlmProviderMismatchChatClient`); a 404 whose provider error envelope says the model is not known (`error.code` `model_not_found`, Ollama's `model "x" not found` as `error` or `error.message`, Anthropic's `not_found_error` whose message starts with `model:`) is no mismatch and keeps the provider's answer unchanged; only the envelope the chat client read decides (`LlmProviderMismatchChatClient.NamesAnUnknownModel`), never the host or a gateway's page, and a 405 always gets the hint; nothing is retried. The residual risk of a plain URL (a writer of the AiConfiguration changes it and the stored `apiKey` is sent there) is accepted, like for the other configuration types with an endpoint and a Secret key.
- **Legacy: the sealed `providerEndpoint`** (kept for compatibility; prefer `baseUrl` + `apiKey`): `providerEndpoint` of the AiConfiguration named by `apiKeyConfigurationName` (CK attribute `ProviderEndpoint`, a Secret, System.Communication 4.20.0). Its value is the JSON text `{"baseUrl":"https://…","apiKey":"…"}`: the endpoint and the key that goes with it are configured together, so a key is never sent to a URL it was not set for. Requests go to `{baseUrl}/v1/messages` (a trailing slash is dropped), e.g. Microsoft Foundry's `https://{resource}.services.ai.azure.com/anthropic`. `apiKey` absent or empty is a keyless endpoint (e.g. a local gateway): no key header is sent. When `providerEndpoint` is set, the AiConfiguration's `apiKey` is **never** used, not even for a keyless endpoint (`LlmQueryOptions.HasSealedProviderEndpoint`, read by the engine's `ResolveApiKey`). Without it (absent, null or the empty text; white space counts as set and fails) the node sends `apiKey` to `https://api.anthropic.com` as before. `LlmProviderEndpoint.Resolve` reads the value with the engine's guarded AiConfiguration read, registers the whole value as a secret first, then parses strictly: a JSON object with exactly `baseUrl` (rule of `LlmBaseUrl`: absolute, https, plain http only on loopback, no user info, query or fragment) and optionally `apiKey` (text), registered as a secret when not empty. Anything else (not a text, not JSON, another shape, an unknown or repeated member, a member of another type, a URL that breaks the rule) fails the node before any request, whatever `continueOnError` says; the message names the AiConfiguration and the rule or the position (line, byte), never a part of the value. The endpoint URL is logged at Info (`LlmQueryNode.ResolveProviderEndpoint`), the key never. `AnthropicAiQuery@1` does not read `providerEndpoint` or `baseUrl`: it always sends `apiKey` to the Anthropic default endpoint.
- **`temperature` is optional** and not sent when no template, AiConfiguration or node sets one, so the model's default applies. Newer models refuse a temperature, or every value but their default; when the provider answers HTTP 400 `invalid_request_error` naming the temperature, the engine asks **once more without it** and warns once; the rest of the run (later tool rounds, a repair call) stays without it, and a second refusal fails the query. This repeat is in the engine and so applies to `AnthropicAiQuery@1` as well. A repair call is sent at temperature 0 only when the run sends a temperature. The warning quotes the provider's error type and message, masked with the secret registry of the execution and then cut to 300 characters. The refused request is not counted in `usageOutputPath`: `calls` counts the answered calls whose `usage` is summed, and a refused request returns no usage and is not billed.
- **Thinking models and `maxTokens`:** models with adaptive thinking on by default (e.g. `claude-haiku-5-5`) spend output tokens on thinking before the answer, so a very small `maxTokens` (e.g. 300) can cut the answer off (the node then fails with the truncation message). The default of `LlmQuery@1`, 4096, is enough for ordinary answers.
- **Validation when the definition is read:** `responseFormat` must be `json` or `text`, `temperature` (when set) between 0.0 and 2.0 (Anthropic accepts 0–1, OpenAI-compatible endpoints 0–2; the provider refuses what it does not accept; the same range holds for an AiConfiguration's `temperature`), `maxToolResultChars` at least 1 (default 50 000), `provider` a known value (`Anthropic` = 0, the default, or `OpenAiCompatible` = 1). YAML nulls fall back to the defaults.
- **Defaults:** `maxTokens` 4096, `jsonFormatSample` empty, `maxToolRounds` 10, no temperature.
- **Images and PDFs (`attachmentPaths`, both nodes):** read and checked by `Internal/LlmAttachmentLoader` before any call (type from the bytes, the limits `maxAttachments`, `maxAttachmentBytes`, `maxTotalAttachmentBytes`, `maxPdfPages` from `LlmAttachmentDefaults`); provider `OpenAiCompatible` gets images as image parts and a PDF as a `file` part only with the node option `allowPdfAttachments: true` (default `false`: the PDF fails the node before the call, naming the option; `LlmQueryOptions.SupportsPdfAttachments`). Whether a PDF is read depends on the endpoint and model; any HTTP 400 to the request that first sends a PDF (except a context-window or temperature 400) fails the node with "probably does not accept PDF files" and without the answer's body; a 400 in a later tool round keeps the provider's message with its answer (`OpenAiCompatibleChatClient.SendsPdfFirst`). `Anthropic` ignores the option. `maxPdfPages` applies to both providers. Images above `maxImageDimension` (default 1568 px) are downscaled by `Internal/LlmImageDownscaler` (SkiaSharp) to a JPEG with `imageJpegQuality` (85) before the limits are checked on the bytes sent; an answer without a provider JSON error (an error object, also as the only element of an array) is reported as a gateway/ingress refusal (`Internal/LlmIntermediaryError`), except an HTTP 400 to a request with a PDF, which is the PDF refusal above. Details in `nodes-transform.md`; tests `LlmQueryAttachmentTests`, `LlmQueryImageDownscaleTests`.
- **MCP client name** in the handshake is `OctoMesh-LlmQueryNode`.
- **MCP through McpConfigurations (`mcpConfigurationNames`).** A tenant admin defines each MCP server once as a
  `System.Communication/McpConfiguration` (4.28.0): `ServerUrl` (the full MCP endpoint, used as is - nothing is
  appended, unlike the legacy `mcpServerUrl`; https, plain http only on a loopback address, no user info, query or
  fragment - the `LlmBaseUrl` rule, with or without a credential), the identity (`ServiceAccountConfigurationName`,
  or the Secret `AccessToken` sent as bearer token, or neither for a public server - both set fails the run, without
  naming the token; `AllowCallerDelegation`, default false, needs the service account) and the ceiling of tools (`AllowAllTools`, default false, or the list
  `AllowedToolNames`; false with an empty list = no tools). The node names one or several of them; the
  pipeline needs a `Uses` association to each. **First pass:** before any token exchange or MCP call the engine
  reads and checks every named configuration (it exists, its type, the service account / access token pair, the
  `ServerUrl` rule; `McpConfigurationSettings.EnsureUsable`): a pair or a `ServerUrl` that breaks the rule fails the
  run naming the rule, never the value, even when another configuration would have been usable, so no call is made to
  a first configuration before a second one is refused. Then, per configuration, the engine (`LoadConfiguredMcpToolsAsync`) opens its
  own `LlmMcpSession` (own token, own MCP session id) and offers the tools in **ceiling ∩ node `mcpToolNames`** (no
  node list = the whole ceiling; names case-insensitive). A configuration is used only when it is really an
  McpConfiguration (type checked, fail-closed: a configuration of another or unknown type is no ceiling) and gets no
  MCP call, with one warning naming it and the reason, when it has no `ServerUrl`, allows no tools (`AllowAllTools`
  false and `AllowedToolNames` empty: the form cannot check that pair), allows none of the node's `mcpToolNames`, or
  when the node runs with `identity: Caller` and `AllowCallerDelegation` is false or no service account is set
  (delegation exchanges the caller's token through the configuration's service account, so it needs one). With
  `AllowAllTools` true a stored `AllowedToolNames` is ignored. A name the pipeline does not know (no such
  configuration, or no 'Uses' association) is a configuration error: the run fails before any MCP or model call,
  like a missing AiConfiguration, and `continueOnError` logs it as error instead. A `tools/list` answer that is not
  MCP gets one warning naming the host and the HTTP status, "not a JSON-RPC response" or the JSON-RPC error code,
  never the body or a header (`Internal/LlmMcpSession`, also for `AnthropicAiQuery@1`). The failure messages of
  `LlmQuery@1` (empty answer, no text, tool rounds exceeded) name the model and the provider
  (`LlmQueryOptions.ProviderName`); `AnthropicAiQuery@1` keeps "Claude". The `AccessToken` is registered as a secret of the
  execution before anything is logged, and `McpConfigurationSettings.ToString` leaves it out. **Collisions:** a tool name that more than one server offers is offered on every
  one of them as `{configurationName}__{toolName}` (the configuration name reduced to letters, digits, `_` and `-`);
  a call of that name goes to its own server with the original tool name (`Internal/McpToolSet`). A prefixed name over
  64 characters, or one that is still not unique, is left out with a warning; so is a tool whose plain name another
  server's prefixed tool already has. **Refusal:** a tool call outside the
  offered set is refused with an error result and a warning and never reaches a server, whichever path loaded the
  tools. **Legacy:** without `mcpConfigurationNames` nothing changes (`AiConfiguration.McpServerUrl` > node
  `mcpServerUrl`, the node's `mcpServiceAccountConfigName` / `identity`, `mcpToolNames` as the only filter); with both
  set the McpConfigurations win and one warning names the ignored legacy settings. Tests
  `LlmQueryEngineMcpConfigurationTests`.

  ```yaml
  - type: LlmQuery@1
    apiKeyConfigurationName: claude
    question: "Which open work orders does asset 4711 have?"
    mcpConfigurationNames: [octo-mcp, docs-mcp]   # each brings URL, identity and allowed tools
    mcpToolNames: [search, get_entity]            # optional, narrows across all servers
  ```

**Redirects are not followed and no cookies are kept** by the providers' HTTP client (`AddLlmProviderHttpClient`, for both nodes and both providers): a handler that follows redirects would send the request and its data to the origin a redirect names, and with it the custom header `x-api-key` (.NET drops `Authorization` on a redirect to another origin, not custom headers). A 3xx answer fails with a message that names the redirect and asks for the endpoint that answers.

Tests: `LlmQueryConfigurationTests` (defaults, the rules, YAML, schema), `LlmQueryNodeTests` (mapping, sealed endpoint with and without key, the configuration key never sent to it, malformed values, temperature, repeat), `LlmQueryNodeGoldenParityTests` (the golden pipeline shapes of `AnthropicAiQuery@1` through `LlmQuery@1`: document analysis and knowledge generation match the files of `AnthropicAiQuery@1` byte for byte; the chat with MCP tools has its own file `Resources/GoldenRequests/LlmQuery/chat-mcp-delegation.txt`, which differs only in the client name and that request's length), `LlmQueryNodeSecretMaskingTests` (a provider at the sealed endpoint that echoes its key, an MCP server that echoes the delegated bearer), `LlmProviderHttpClientTests` (a 307 to another origin is not followed, no cookie is sent back, for both providers), `OpenAiCompatibleChatClientTests` and `LlmQueryOpenAiGoldenRequestTests` (provider `OpenAiCompatible`), and the integration tests `LlmQueryPipelineIntegrationTests` (including a keyless OpenAI-compatible endpoint and a tool round through the real orchestrator).

#### McpToolCallNode

`McpToolCall@1` calls **one allowlisted tool** on the tenant's OctoMesh MCP service, deterministically and as a configured service account — no model decides anything. Typical use is the write after an `AnthropicAiQuery@1` step: the model only reads and returns schema-valid JSON, then the pipeline writes it through `knowledge_upsert_page` / `knowledge_link` as `knowledge-curator`, so the MCP tool's content guard and versioning apply (write path W1; node idea from the KnowledgeCapture prototype).

| Parameter | Type | Description |
|-----------|------|-------------|
| `AllowedTools` | string[] | **Required, non-empty.** The exact MCP tool names this node may call. No "call any tool" mode. |
| `ToolName` | string? | The tool to call. Exactly one of `toolName` / `toolNamePath`. |
| `ToolNamePath` | string? | JSONPath to a string naming the tool (e.g. chosen by an earlier step). Still checked against `allowedTools`. |
| `ArgumentsPath` | string? | JSONPath to a JSON **object** sent as the tool arguments. Not set = `{}`. Anything other than an object fails the node before any call. |
| `ExecutionIdArgument` | string? | Name of a top-level tool argument that receives the **id of the current pipeline execution** (GUID string), e.g. `runRef` for `knowledge_upsert_page`, so the page version references the exact run. Replaces an argument of the same name from `argumentsPath`; not set = arguments unchanged. An empty name or one with leading/trailing spaces is a configuration error. |
| `AiConfigurationName` | string | **Required.** Well-known name of the `System.Communication/AiConfiguration` whose `McpServerUrl` is used (handed over via the pipeline's `Uses` association). The tenant is appended: `{url}/{tenantId}/mcp`. The URL must be on the adapter's MCP server allow-list (below). |
| `McpServerUrl` | string? | **Refused.** A node-level URL fails the node with an error naming `aiConfigurationName`; there is no fallback URL. |
| `McpServiceAccountConfigName` | string | **Required.** Well-known name of the `System.Communication/ServiceAccountConfiguration` the call runs as. The pipeline must link it with a `Uses` association. |
| `TargetPath` | string | Where the result is written (`documentMode` / `targetValueKind` / `targetValueWriteMode` as usual). |
| `TimeoutSeconds` | int | Timeout of the MCP calls (default 90, must be positive). |
| `ContinueOnError` | bool | Continue when the **call** fails. Never applies to configuration errors or allowlist violations. |

```yaml
- type: McpToolCall@1
  description: Write the generated page as knowledge-curator
  allowedTools: [knowledge_upsert_page]
  toolName: knowledge_upsert_page
  argumentsPath: $.page            # built by earlier nodes from the AI answer
  aiConfigurationName: AiConfig    # McpServerUrl; pipeline needs a Uses association
  mcpServiceAccountConfigName: knowledge-curator
  executionIdArgument: runRef      # the page version records this execution's id
  targetPath: $.write
```

The execution id is the one of the pipeline that runs the `McpToolCall@1` node. When the node sits in a pipeline that is
called through `ToPipelineDataEvent@1` (e.g. a dedicated write pipeline), that is the id of the called pipeline's
execution, not of the caller. Without an execution id (empty GUID) the argument is sent unchanged and a warning is logged.

Behaviour and order of checks (tests `McpToolCallNodeTests`, `McpToolCallNodeIntegrationTests` against an in-process ModelContextProtocol 2.2.0 server — the SDK of octo-mcp-service):

1. Configuration (allowlist present, one tool-name source, no node `mcpServerUrl`, `aiConfigurationName`, service account, timeout, `executionIdArgument` name), tool name, **allowlist** (exact, case-sensitive), arguments (plus the execution id), service account and endpoint are resolved **before** a token is requested or any request is sent. A violation fails the node with *"MCP tool 'x' is not in this node's allowedTools [...]. The tool was not called."*
   - **Service account, linked only:** `mcpServiceAccountConfigName` must be a `System.Communication/ServiceAccountConfiguration` in the pipeline's configuration list (its `Uses` association, or the adapter default the controller hands to a pipeline that links none). Any other name fails the node and names the configuration and `Uses`.
   - **Endpoint, fail closed:** the URL is the `McpServerUrl` of the `System.Communication/AiConfiguration` named by `aiConfigurationName`, with the https rule of the LLM base URLs (plain http only on a loopback address, no user info, query or fragment). It must be on the adapter's **MCP server allow-list**: `Adapter:McpServerAllowList` (env `OCTO_ADAPTER__MCPSERVERALLOWLIST`, chart value `mcpServerAllowList`, set only by the cluster: the communication operator passes `operator.mcpServerAllowList` of octo-helm-core to every mesh adapter as `--set mcpServerAllowList`, also when empty, so no ValueOverride or ValuesYaml of an adapter entity can set it; the chart always renders the variable and the adapter reads the list only from it, never from an appsettings file or another configuration source, and the operator refuses a rendered adapter whose variable is not the cluster's value), base URLs separated by comma, semicolon or white space, e.g. the installation's MCP service `https://mcp.example.com`. An entry allows the same scheme, host and port and every path below its own path (whole segments). Entries that break the URL rule are ignored with a warning. **Empty by default: no token is sent to any URL**, the node fails and names the host and the setting, never the token. Tenant data (pipelines, AiConfigurations, adapter entities, restored archives) cannot extend the list; only the cluster's `operator.mcpServerAllowList` can. A node-level `mcpServerUrl` is refused with an error naming `aiConfigurationName`. Every refusal is a configuration error, never subject to `continueOnError`.
   - **Residual limit:** whoever may edit the AiConfiguration and the pipeline of a tenant still chooses which listed MCP server and which linked service account a node uses; the allow-list closes sending a token to any other host. Tests `McpToolCallNodeEndpointTests`, `McpServerAllowListTests`.
2. **Identity, fail-closed:** the token comes from `IServiceAccountTokenService.AcquireServiceAccountTokenAsync` — client credentials (or the impersonation grant for a secret-less configuration), **returned** and cached per `(TenantId, ClientId)` until 60 s before expiry, **never** written into the process-wide `IServiceClientAccessToken` (the adapter's own identity, shared by concurrent pipelines — reading a token back from it after `EnsureTokenAsync` could hand one pipeline another pipeline's account). No token → the node fails; it never sends an unauthenticated request (unlike `AnthropicAiQuery@1`'s degrade path). The token is registered as a secret (masked in diagnostics) and redacted from every error message.
3. **MCP Streamable HTTP** (`Internal/McpToolClient`): `initialize` → `notifications/initialized` → `tools/call`, with `Authorization: Bearer` and the `Mcp-Session-Id` the server hands out; JSON and SSE answers (notifications before the answer are skipped).
4. **Result:** `structuredContent` when present, else a single text content parsed as JSON (a repeated key in that text: the last value wins), else the text.
5. **Errors:** a well-formed JSON-RPC error answering the request (`jsonrpc` "2.0", the request's `id`, an integer `code`, a text `message`) fails with *"MCP error {code} on tool 'x': {message}"*, the message masked and cut to 300 characters; a JSON body with an `error` object that lacks any of these (a gateway's error envelope), and a body that repeats an object key anywhere or that the parser rejects for any reason, counts as an answer without a JSON-RPC result (a repeated key would make `JsonObject` throw an exception naming the key, outside `continueOnError`); a tool result with `isError: true` with *"MCP tool 'x' returned an error: {text}"* (the tool's own code, e.g. a content-guard refusal, is in the text); another HTTP status, or an answer without a JSON-RPC result, with the status and the standard name of its code (never the server's reason phrase), the content type and the length of the answer only, never its text (the body of a wrong endpoint can echo the request); a timeout names the limit. The quoted tool text is cut only after the token has been masked in the whole text, so a token longer than the excerpt never leaves its head in the message.
6. The node needs no data session — it touches no repository; what the identity may write is decided by the MCP service and the identity's roles/data policies.

#### StatisticalAnomalyNode

Detects anomalies using statistical methods.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | Value path to monitor |
| `GroupByPath` | string | Optional grouping field |
| `ContextPath` | string | Additional context data |
| `Method` | enum | Z-Score, IQR, PercentChange, MovingAverage |
| `Threshold` | double | Detection sensitivity |
| `MinSamples` / `MaxSamples` | int | Stateful monitoring parameters |
| `WindowSize` | int | Moving average window |
| `ResetStatistics` | bool | Stateless vs. stateful mode |

**Detection Methods**:
- **Z-Score**: Threshold in standard deviations (default 3.0)
- **IQR**: Interquartile range-based (threshold = multiplier)
- **PercentChange**: Change from last value (threshold = percent)
- **MovingAverage**: Deviation from moving average (threshold = percent)

#### MachineLearningAnomalyNode

Advanced ML-based anomaly detection for complex pattern detection.

#### DistinctNode

Removes duplicate objects from arrays.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | Array path |
| `DistinctValuePath` | string | Field to check for uniqueness |
| `TargetPath` | string | Output location |

#### FilterLatestUpdateInfoNode

Filters to keep only the latest update info per entity, avoiding duplicate writes in one batch.

- Several inserts of the same RtId (e.g. several readings of a new device in one batch) collapse into one insert; the latest insert wins (by `RtChangedDateTime`, ties resolved by batch order; an item without timestamp counts as the previous item in the batch).
- Plain updates that follow the latest insert of the same RtId are folded into that insert attribute by attribute (later values win; attributes of older, replaced inserts are dropped), so one insert carries the latest values. Updates with an update guard, secret clearing or record array item updates are not folded.
- Updates without an insert in the batch keep the latest update per entity; deletes keep the latest delete.
- Inserts of different RtIds, single inserts and inserts without an RtId pass through unchanged.

#### PlaceholderReplaceNode

String template substitution with variable replacement for dynamic string generation.

#### RenderDelimitedTextNode

Renders an array of records into ONE delimited-text document: one row per array element, one
column per configured entry.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | JSONPath of the source **array**; each element must be an object |
| `TargetPath` | string | Receives the rendered document as a single string |
| `Delimiter` | string | Text between columns (default `\|`); exactly one character, never a line break |
| `LineEnding` | enum? | `Lf` when unset, or `CrLf` - never taken from the operating system |
| `TrailingNewLine` | bool? | Append a final record separator; true when unset |
| `OnDelimiterInValue` | enum? | `Fail` when unset, or `Replace` / `Strip` |
| `Replacement` | string | Substitute used by `Replace`; defaults to empty, which equals `Strip` |
| `Columns` | ICollection | Output columns in order: `Value` (constant), `ValuePath` (relative, single-valued JSONPath), `Required` |

A column entry with neither `Value` nor `ValuePath` renders **empty** - that is how a fixed
layout expresses a reserved field, and such layouts are mostly reserved fields. Setting both is a
configuration error. `Required` turns an empty rendered value into a failure naming the record
and the column; left unset a column is optional, which is the normal case.

**Value to text**: a string emits its value; a number emits its **raw JSON token**, so `1.62`
stays `1.62` and `0.00` stays `0.00` and no culture can reshape it; a boolean emits
`True`/`False` (the convention `Concat@1` and `FormatString@1` already use); an absent or null
value emits nothing. An object or array at a `ValuePath` is **refused** - it would be serialised
as indented multi-line JSON and silently destroy the record structure.

> **No quoting, by design.** Fixed-layout delimited formats generally have no escaping
> convention, so emitting quotes would send them onward as payload. A value carrying the
> delimiter, CR or LF is therefore refused (`Fail`) or rewritten (`Replace` / `Strip`, both
> logged) - never passed through, because it would shift every column after it and the receiving
> side cannot tell the difference. Constants are checked the same way. A `Replacement` that
> itself contains the delimiter or a line break is rejected up front, since it would only move
> the problem.

> **A record that is not an object is refused**, because every read column would render empty
> while the constants print - structurally valid rows with no content in them.

> **An empty input array writes an empty string - it never skips the write.** This matters when
> a downstream guard decides whether to deliver: a typical `If@1` compares the rendered text
> against `""`, and with the path absent that comparison reads `null`, making "not empty" TRUE
> and letting the empty delivery through. Writing the empty string keeps the guard meaningful.
> A `Path` that is not an array is a wiring mistake and fails instead.

**Configuration errors fail before any work**: an empty or null `Columns` list, a null entry in
it, a column setting both `Value` and `ValuePath`, an unusable `Delimiter` or `Replacement`, and
a blank `Path`/`TargetPath`, a `Delimiter` that is not exactly one character, an undefined `LineEnding`/`OnDelimiterInValue`, and any `Path`/`ValuePath` that does not parse or that selects a set. Nothing is written and the chain does not continue in those cases.

#### ConvertToCsvNode

Turns an array of records into ONE CSV document (`ConvertToCsv@1`). Generic: it knows
nothing about a particular customer format. Not a replacement of `RenderDelimitedText@1` - that
node writes a fixed layout **without** quoting on purpose; this one writes real CSV.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | JSONPath of the source **array**; each element must be an object |
| `TargetPath` | string | Receives the document (text, or base64 with `OutputAsBase64`) |
| `Delimiter` | string? | Exactly one character, `;` when unset; never a line break or a double quote |
| `LineEnding` | enum? | `CrLf` (RFC 4180) when unset, or `Lf` - never from the operating system |
| `IncludeHeader` | bool? | Header row first; true when unset |
| `Quoting` | enum? | `Minimal` when unset (only values that need it), `Text` (strings, dates and header cells; not numbers or booleans), `All` (every non-empty cell) |
| `TrailingDelimiter` | bool? | Every row, the header included, ends with the delimiter; false when unset |
| `TrailingNewLine` | bool? | A line end after the last row; true when unset |
| `ByteOrderMark` | bool? | UTF-8 BOM in front of the document (Excel needs it); false when unset |
| `OutputAsBase64` | bool? | Write base64 of the UTF-8 bytes (BOM included) instead of text; false when unset. This is the content `CreateFileSystemUpdate@1` stores as a file-system item; `SendEMail@2` then attaches the stored item by its binary id (it cannot attach base64 directly) |
| `ContentLengthTargetPath` | string? | Optional path for the byte length of the UTF-8 document (a long), for nodes that need it explicitly |
| `Culture` | string? | Culture of all numbers and dates unless a column names its own, e.g. `de-AT` (decimal comma); unset or empty is invariant (decimal point) |
| `Columns` | ICollection? | Output columns in order, see below; unset takes every scalar property of the records |

A column has `Header` (defaults to the last name of `ValuePath`), `ValuePath` (relative,
single-valued JSONPath) **or** `Value` (constant), `DataType`, `Format`, `Decimals`, `Factor`,
`TimeZone` and `Required`. Neither `ValuePath` nor `Value` gives an empty column.

**`DataType`** (`Auto` when unset): `Auto` follows the value; `String`; `Number`; `Boolean`;
`DateTime`. (The property is called `dataType`, not `type`: `type` inside a pipeline definition is
taken by the serializer and would never reach the column.)

- **Numbers** keep their raw JSON token when no `Format`, `Decimals` or `Factor` is set (`0.50` stays
  `0.50`). Otherwise the value is multiplied by `Factor`, rounded to `Decimals` **half away from
  zero**, then formatted with the .NET format string `Format` and the column's culture (see
  below; invariant by default: decimal point, no thousands separator). `0.###` writes `14` and
  `0.546`, `0.000` writes `14.000`; with `Culture: de-AT` they write `14` and `0,546` / `14,000`. With a
  culture set but no `Format`/`Decimals`/`Factor` the number is still localized (`0.50` becomes
  `0,50`). A thousands separator appears only when the format asks for one (`#,##0.00`). Note the
  order: a column with `Factor: 4` computes from the unrounded source value, which differs from
  4 × the *written* neighbouring column once the source has more decimals than `Decimals`.
- **DateTime** reads an ISO 8601 string; **a value without an offset is read as UTC**, like the
  stream-data nodes read one. It is converted into `TimeZone` (IANA id, UTC when unset) and written
  with `Format` (`yyyy-MM-ddTHH:mm:ss` when unset) in the column's culture (it only matters for
  names such as `dddd` / `MMMM`). `TimeZone` is allowed on a DateTime column only.
- **Culture** (`culture` on the node, overridable per column; a constant cannot carry one): unset
  or `""` is the invariant culture (decimal point). A culture such as `de-AT` writes a decimal comma
  and German day and month names. **Text read from a string is always read invariant** (`"1234.5"`
  is 1234.5 whatever the output culture): the source is data, not a user's input. An unknown culture
  fails the node, which also covers a host running in invariant-globalization mode. With a decimal
  comma use a delimiter other than `,`: `Minimal` quoting does quote a number that contains the
  delimiter, but most readers cope badly with it.
- **Booleans** are written `true` / `false`; absent and null values are empty cells; an object or
  array at a `ValuePath` is refused.
- With `Columns` unset the node takes every scalar property of the records in the order of first
  appearance (nested objects and arrays are left out); the property name is the header.

**An empty array**: with explicit `Columns` a header-only document is written, without `Columns`
an empty string. The write is never skipped (a guard comparing against `""` needs the value), and a
byte-order mark is never put in front of an empty document. A `Path` that is not an array, or a
record that is not an object, fails.

**Configuration errors fail before any work**: blank `Path`/`TargetPath`, a delimiter that is not
exactly one character (or is a line break or `"`), undefined enum values, a null column, a column
with both `Value` and `ValuePath`, `Format`/`Decimals`/`Factor`/`TimeZone` on a constant or on a
type they do not apply to, `Decimals` outside 0-28, an unknown time zone, and value paths that do
not parse or select a set.

The grid-operator layout of the interim CSV delivery is plain configuration:

```yaml
- type: ConvertToCsv@1
  path: $.rows
  targetPath: $.csv
  lineEnding: Lf
  quoting: Text
  trailingDelimiter: true
  byteOrderMark: true
  outputAsBase64: true
  contentLengthTargetPath: $.csvLength
  columns:
    - { header: Datum, valuePath: $.from, dataType: DateTime, format: "dd.MM.yyyy HH:mm", timeZone: Europe/Vienna }
    - { header: kWh, valuePath: $.kwh, decimals: 3, format: "0.###" }
    - { header: kW, valuePath: $.kwh, factor: 4, decimals: 3, format: "0.###" }
    - { header: Status, value: VALID }
```

#### QueryResultToMarkdownTableNode

Formats query results as Markdown tables for report generation.

#### GenerateAndStoreReportNode

Creates and persists reports from pipeline data: calls `{tenantId}/v1/reports/generateAndStore` (or
`generateAndStoreWithRelatedEntity` when a related entity is configured) on the reporting service.

**Authenticated as the adapter.** The reporting routes require a bearer token of the route tenant with the
`octo_api` scope. The node sends the adapter's own service token (`IServiceClientAccessToken`, kept current by
`AdapterAccessTokenService` from `Adapter:ClientId` / `Adapter:IssuerUri`; the borrower's token during a leased execution).
An adapter without a configured client sends the request anonymously with a node warning, and an enforcing reporting service
answers 401 — the node then fails with an error naming the missing credential. Pipelines must not call these routes through a
generic `MakeHttpRequest@1`: that node never carries the adapter's token.

**Output format (`OutputFormat`).** Optional; `Pdf`, `PdfA`, `Xlsx` or `Docx`, case-insensitive; null or left out means `Pdf`. Left out
(or null) the request is exactly the one of earlier versions and carries no format parameter, so existing pipelines stay
valid, unless a report parameter is named `outputFormat` (see below). Any other format is sent as `&outputFormat=<name>`, and the node then requires the report service to confirm
exactly that format in its answer (`outputFormat` next to `fileSystemRtId` and `reportUri`). An answer with no, a
different, or a null confirmation (or one that is not JSON) fails the pipeline execution with a message naming the
requested format and the confirmed one when it is a known format name: an older report service ignores the parameter and stores a PDF, and that must not
pass as a workbook. Only a missing or a `Pdf` confirmation adds the hint to update the report service; another confirmed format says the stored file is not in the requested format. Nothing is written to `TargetPath` in that case. For a non-Pdf format every failed request fails the execution as well: any non-success status (400 for an unknown format, 401/403, 500, ...)
or an exception while sending or reading (an HTTP timeout included; a real cancellation excepted) throws an error naming the requested format, the status and the service's
message, writes nothing to `TargetPath` and does not call the next node. The error says what is known: a failure while preparing the request
(for example an unreadable parameter path) says nothing was sent;
a timeout, a connection failure after sending, and a failure after the service answered say the report may already be stored, so check the target folder before running the pipeline again. A Pdf (or unset) request keeps the earlier behaviour: an HTTP error or
exception is logged and stops that branch without failing the execution. A report parameter named `outputFormat` (any case) is refused, because it would
select a format the node does not verify: use the `OutputFormat` property. This applies to Pdf requests too and is a breaking change for a pipeline that passed such a parameter before (CHANGELOG, Breaking).

```yaml
transformations:
  - type: GenerateAndStoreReport@1
    reportDefinitionUri: /demo/report.trdp
    fileSystemFolderUri: /
    reportFileNamePrefix: report-
    outputFormat: Xlsx
    targetPath: $.report          # { fileSystemRtId, reportUri, outputFormat }
  - type: GetFileSystemContent@1
    rtIdPath: $.report.fileSystemRtId
    targetPath: $.file
    fileNameTargetPath: $.fileName
```

#### CreateFileSystemItemUpdateNode

Creates file system-based update information for file-based entity tracking.

#### ResolveNotificationPlaceholdersNode (`ResolveNotificationPlaceholders@1`)

Substitutes `${...}` placeholders in a notification template's subject and body from the
entities a send path supplies, so every send path resolves the same token the same way.

| Parameter | Type | Description |
|-----------|------|-------------|
| `SubjectPath` / `BodyPath` | string | Where the unresolved subject and body are read |
| `SubjectTargetPath` / `BodyTargetPath` | string | Where the resolved text is written |
| `CustomerPath` | string | The customer entity, or a billing document's own contact snapshot |
| `CommunityConfigPath` | string | The community configuration entity |
| `BillingDocumentPath` | string | The billing document; omitted by a bulk send, which has none |
| `RenderingTypePath` | string | The template's rendering type; decides whether an inline image can be produced at all |
| `LogoContentId` | string | Content id `${community.logo}` refers to (default `community-footer`) |

**The catalog is the contract.** Which tokens exist, which entity each reads from and how the
raw value becomes text all live in `NotificationPlaceholderCatalog.cs`; a pipeline declares only
which of the three sources it can supply. Adding a token is a catalog change, not a pipeline
change.

**Missing values are two different things.** A source that is present with an empty attribute
substitutes nothing and warns — a private customer has no company name, which is data, not a
fault. A source that was never supplied fails the node: the resolver cannot tell an absent
entity from an empty value, and blanking it silently is how a billing token on a bulk path, or a
customer token for an address matching no customer, reaches a recipient as a gap. `ForEach@1`
decides the blast radius through `ContinueOnError`; the three EnergyCommunity send pipelines
leave it unset, so the first refusal aborts the batch.

**The line is drawn at the configured path, and only there.** Presence is decided by whether an
object sits at `CustomerPath` / `CommunityConfigPath` / `BillingDocumentPath` — not by whether
the attribute under it exists. An attribute path descends several levels
(`Contact.Attributes.Address.Attributes.Phone.Attributes.Number`), and a customer supplied
*without* its `Contact` sub-entity is indistinguishable from one whose fields are empty: fifteen
tokens blank, a warning, and the mail goes. That is deliberate — moving the line to the
attribute would turn every genuinely empty optional field into a failed batch — but it means the
guarantee is "this pipeline handed me the entity", not "this token has a value".

---

### Load Nodes

Load nodes persist data to various storage systems.

#### ApplyChangesNode

Applies entity updates to MongoDB.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | Location of EntityUpdateInfo collection |

**Features**:
- Transaction management with retry logic (5 attempts)
- Semaphore-based concurrency control
- Write-conflict handling (MongoDB error code 112)
- Duplicate deduplication (keeps latest update only)
- Automatic operation result validation

**Supported Operations**: Insert, Update, Replace, Delete

#### ApplyChangesNode2

Alternative implementation with different transaction strategy.

When one batch holds several updates for the same entity they are merged into one update; for a
conflicting attribute the later value wins. Values are compared **structurally** (lists, dictionaries,
records and JSON trees by content, numbers by value), so equal content is no conflict. A real conflict
produces one warning per entity and batch naming all conflicting attributes with compact values
truncated to 200 characters; credential-like attributes are shown as `<redacted>`.

##### A delete and other changes of the same entity

The order inside the batch counts. Updates are merged when CK type id and RtId are equal. Between a delete and another
change, the entity is the same when the RtId is equal and both CK types are stored in the same collection
(`CkTypeGraph.DefiningCollectionRootCkTypeId`), so a delete that names the base type and an update that names the derived
type belong together. The RtId alone is not enough: it is unique within a collection, not in the tenant. A CK type the
cache does not know matches only itself.

| Changes of one entity, in this order | `ApplyChanges@2` |
|--------------------------------------|------------------|
| Update or replace, then delete | the delete wins, also when the two name different CK types of one collection |
| Delete, then update or replace (also record array item updates and Secret clears) | the node fails with `APPLY_CHANGES_DELETE_THEN_UPDATE`; nothing of the batch is written |
| Delete, then insert | both reach the engine, which deletes first. The delete archives the entity and its RtId stays taken, so the insert of an existing RtId fails on the duplicate key and the batch is rolled back. Create the new entity with a new RtId |
| Delete, then insert, then update | as delete, then insert: the update belongs to the new entity |

`APPLY_CHANGES_DELETE_THEN_UPDATE` (`ApplyChangesDeleteThenUpdateException`) names CK type id and RtId of every
such entity (the message at most 20, `Entities` all of them). The delete and the update contradict each other, and
keeping the update would, for example, release and number a document the pipeline wanted to delete. The check runs in
a dry run and with `targetTenant` too. **A pipeline that gets the error** has to decide: it sends only the delete or only
the other change. Two `ApplyChanges@2` nodes do not help, because the engine refuses a change of an archived entity as
not found, and then the delete of the first node is already committed.

With `targetTenants` (the master-data sync) the same order is no error: there it means that the source entity was
created again, and the copy is replaced as a whole.

`ApplyChanges@1` (deprecated) has no such check: apart from inserts it keeps only the last change of each entity, so an
update after a delete wins and the delete is dropped without an error.

##### Unique keys and concurrent writers: `onDuplicateKey`

A unique index on the CK type (`Unique` / `UniqueNotDeleted`) is the only check that holds when two callers
write the same natural key at once; a pipeline's own "does it exist yet" lookup reads before it writes, so
both callers pass it. With `onDuplicateKey: Report` and `duplicateKeyTargetPath` the node writes `true` there
when the write was refused and nothing was stored, and `false` when the write was stored; the pipeline carries
on and answers for itself. Without Report (the default `Throw`) the refusal fails the pipeline, as before.

| Situation | Report (with `duplicateKeyTargetPath`) | Throw (default) |
|-----------|----------------------------------------|-----------------|
| Write stored | flag `false` | continues |
| Unique index refuses (E11000) | rolled back, flag `true` | pipeline fails |
| WriteConflict (112) that clears within the retries | retried; then stored (`false`) or refused (`true`) | retried; then stored or fails |
| WriteConflict (112) that outlasts the retries | rolled back, flag `true` (never a silent success) | pipeline fails |
| Engine reports errors in its operation result (validation) | logged as an error, rolled back, **no flag written**, pipeline continues | logged as an error, rolled back, pipeline continues |
| Any other exception | pipeline fails | pipeline fails |

The validation row is the node's behaviour before the retry change and stays unchanged: the flag is then absent (or
still holds the value of an earlier iteration of a `ForEach@1`). A pipeline must therefore read only an
explicit `false` as "stored"; the sample answers neither branch in that case, so the method returns no
result and the caller gets `METHOD_HANDLER_FAILED`.

Within one adapter process the node writes one batch at a time (a process-wide semaphore). Two adapter
replicas do not share that lock: while replica A's transaction holds an uncommitted insert of a key, replica
B's insert of the same key meets a MongoDB **WriteConflict (112)**, which the repository wraps in an
`OperationFailedException`. The node looks for 112 anywhere in the exception chain, aborts the transaction
and retries on a fresh session, up to six attempts with a jittered exponential wait (ceilings 25, 50, 100,
200, 400 ms, of which a random half to all is used; about 0.4 to 0.8 s in total). Once A has committed, B's
retry meets the unique index and is reported as a duplicate; if A rolls back, B's retry stores the record.
The node releases the process-wide semaphore for the wait and takes it again before the next attempt, so
the other `ApplyChanges@2` runs of the same adapter (every pipeline and tenant) go on meanwhile.

Before the retry change the node recognised 112 only unwrapped: the wrapped conflict failed the pipeline, and a CK
method pipeline answered `METHOD_HANDLER_FAILED` instead of its declared conflict error. The old retry loop
also ended without an error and without the flag when its attempts ran out, so a pipeline read "stored"
although nothing was written.

**Pattern: book a slot without double booking.** The CK type declares a `UniqueNotDeleted` index on a slot
key (`<resourceRtId>|<slotStartUtc>`); the method pipeline inserts with `ApplyChanges@2`
`onDuplicateKey: Report`, then two complementary `If@1` branches write either `{"value": true}` or
`{"error": {"code": "CONCURRENT_CHANGE", ...}}` (a code the method declares in its `errors`) and
`SetPipelineExecutionResult@1` returns it. A move of a booking is an UPDATE of the slot key and is covered
the same way. Sample: [`docs/examples/slot-booking-method.yaml`](examples/slot-booking-method.yaml); the
integration test `SlotBookingConflictTests` runs it (12 parallel bookings: 1 booked, 11 `CONCURRENT_CHANGE`;
10 parallel moves into one slot: 1 success, 9 conflicts; a second replica holding the slot).

Limits of the pattern:

- Declare the unique index in the type's **first** version. Adding a unique index to an existing type that
  already holds data is a **Major** change of the CK model and fails on duplicates already stored.
- Cancelling must delete the booking (soft delete); a cancelled booking that is only marked keeps the slot
  blocked under `UniqueNotDeleted`.
- A slot capacity above 1 or variable durations need one claim entity per slot unit, written in the same
  `ApplyChanges@2` batch (all or nothing).

#### Origin of archive rows (all three archive load nodes)

Every archive row records whether it was entered manually or delivered automatically. The three load
nodes below declare it:

| Parameter | Type | Description |
|-----------|------|-------------|
| `Origin` | enum | `Automated` (default — a pipeline without it writes exactly as before) or `Manual` |
| `ManualReason` | string? | Optional reason stored with every manual row; only allowed with `Origin: Manual` |
| `ManualReasonAttributePath` | string? | `SaveStreamDataInArchive@1` and `SaveTimeRangeStreamDataInArchive@1` only: attribute on the upstream entity carrying a per-row reason (removed from the attributes, wins over `ManualReason` when not empty). The CK type must declare the attribute, otherwise `CreateUpdateInfo` refuses it — prefer `ManualReasonPath` |
| `ManualReasonPath` | string? | `SaveStreamDataInArchive@1` and `SaveTimeRangeStreamDataInArchive@1` only: path, relative to each item at `Path`, that carries the reason of that row, e.g. `$.manualReason` next to `rtEntity` in the update info. Read from the DataContext, so the CK type needs no reason attribute. Wins over `ManualReasonAttributePath` and `ManualReason` when not empty |
| `ManualReasonProperty` | string? | `SaveTimeRangeSeriesInArchive@1` only: property of each value object that carries the reason of its row. Wins over `ManualReason` when not empty |
| `WriteResultPath` | string? | All three nodes: path the write result `{ stored, skipped, skippedByReason }` is stored at |
| `FailOnSkippedRows` | bool | All three nodes: fail when the archive did not store every row, for any reason including `CkTypeMismatch` (default `false`: rows not stored are logged per reason, see below) |

The write result says how many rows the archive stored and why the others were not
(`LowerPrecedence`, `ManualValueProtected`, `CkTypeMismatch`). Losing rows are a normal outcome for
automated deliveries; a manual row that cannot be stored always fails the node.

How rows not stored are logged:

| Rows not stored | Without `FailOnSkippedRows` | With `FailOnSkippedRows` |
|-----------------|-----------------------------|--------------------------|
| Only automated rows with `CkTypeMismatch` | Debug line with the counts | Node fails |
| Any other reason among them (`LowerPrecedence`, `ManualValueProtected`, a later reason) | Warning listing all reasons, `CkTypeMismatch` included | Node fails |
| A manual row among them | Node fails | Node fails |

`CkTypeMismatch` of automated rows is logged at Debug because it is the expected result of a common
pattern: a pipeline hands one update list to one archive node per archive, and each archive keeps
only its own CK type, so the rows of the other types are skipped on every run. As a warning that was
~73,000 lines per hour on one tenant, and it hid the skips that matter. A summary once per node and
interval was not chosen: it would need state per node across runs and a timer in the adapter, and
the counts are already available per run at `WriteResultPath` (`skippedByReason.CkTypeMismatch`),
where a pipeline can check them. To find a real mis-routing, read that result or set
`FailOnSkippedRows`, which still fails for `CkTypeMismatch`.

A manual row records its writer as resolved by the platform, never from the data: the **verified user
caller**, by its readable name (`VerifiedPrincipal.Name`, else `SubjectId`), when the trigger authenticated one; otherwise the **client id of
the service identity** the pipeline runs under (a file-based manual import has no user caller); and when
the execution acts as the system context, `pipeline:<pipelineRtId>`. The writer is never empty and a
manual write is never refused for lack of a caller. The writes run with the execution's rights like every
other write. An unknown `Origin` value fails the pipeline registration (strict YAML deserializer); a
reason without `Origin: Manual` fails the node. An archive that ranks by the reserved precedence key
`$Origin` keeps a manual value against every later automated delivery.

```yaml
- type: SaveTimeRangeStreamDataInArchive@1
  path: $.updates
  archiveRtId: ec0000000000000000000a10
  origin: Manual
  manualReasonAttributePath: Reason
```

#### Partial delivery: a missing column keeps its value, an explicit null clears it (all three archive load nodes)

The archive treats a column a row does not name differently from a column named with null: a column
that is **not named keeps its stored value**, a column **named with null is cleared**, and a new row
stores NULL for every column it does not name (engine rule,
`octo-construction-kit-engine-mongodb/docs/streamdata-archive-concept.md`, "Partial delivery"). The load nodes hand that distinction on
unchanged, so a pipeline decides by the shape of its data:

| In the document | What reaches the archive | Effect on a stored row |
|-----------------|--------------------------|------------------------|
| property with a value | the column with that value | replaced |
| property with JSON `null` | the column, named, with `null` | cleared |
| property missing | the column is not named | kept |

- `SaveStreamDataInArchive@1` / `SaveTimeRangeStreamDataInArchive@1`: `CreateUpdateInfo@1` writes a
  JSON null as an attribute with a null value and skips a value path that matches nothing; the update
  info keeps both through the data context, and the save node passes the attribute dictionary on.
- `SaveTimeRangeSeriesInArchive@1`: a series or value property holding JSON `null` becomes a named
  column with null; a missing property, an object or array, and a value the enum conversion cannot map
  stay unnamed (`TimeRangeSeriesShaper.TryReadColumn`).
- **Enum columns:** a JSON null on an **optional** enum attribute (`isOptional: true`) reaches
  the archive as a named null, so `CreateUpdateInfo@1` clears an enum column such as a quality code. On a
  **required** enum the node fails with `Path '<path>' cannot be set to null: the enum attribute '<name>'
  ... is not optional.` (an `InvalidPathException` of the engine, thrown before the update is built).
  `SaveTimeRangeSeriesInArchive@1` skips the conversion for a null and clears either kind.
- **Record members, opt-in per node:** with `explicitNullCreatesRecords: true` on
  `CreateUpdateInfo@1`, a JSON null on a record member such as `Amount.Value` while the update holds no
  `Amount` yet creates the record with that member as a named null, so the null reaches the archive;
  members of the record that are not sent stay unnamed. A record none of whose members are sent stays
  missing. The node then calls the path evaluator with `RtPathNullHandling.CreateMissingRecords` (engine
  `octo-construction-kit-engine/docs/runtime-semantics.md`). **The default (`false`) drops such a null** and the record stays
  missing, as before. Keep it off for runtime entities: an update replaces a stored record with the
  one it carries, so a record holding only the null would lose the other stored members, an insert or
  replace fails on a required record member that was not sent, and a null on a required enum member would
  fail the node. A null on a member of a record the update already holds (because another member carries a
  value) is a named null in both modes.
- The anchor entity of `SaveTimeRangeSeriesInArchive@1` (a runtime entity, not an archive row) still
  ignores a null column value: it keeps the attribute it had.

- **Record members reach their columns on raw archives too (engine-mongodb):** the save node
  hands the record on as one attribute (`Amount` -> record); the repository expands it into the member
  columns (`Amount.Value`, `Amount.Unit`) on both paths. Before that engine fix the raw path dropped the
  record, so a pipeline write left every member column as it was, values and nulls alike.

Tests: `TimeRangeSeriesShaperTests` (null, missing, value per scope), `ArchiveNullVersusMissingChainTests`
(document -> `CreateUpdateInfo@1` -> real data context -> raw and time-range save node; enum and record
member cases with and without `ExplicitNullCreatesRecords`; the repository is a fake), and `RawArchiveRecordMemberPipelineIntegrationTests`
(integration, `StreamDataPipelineFixture`: real orchestrator, `CreateUpdateInfo@1` ->
`SaveStreamDataInArchive@1` -> the real `CrateDbStreamDataRepository` on CrateDB; a row seeded in the
REST shape, then a member value, an explicit null, a member left out, and a null on a member of a record
the update does not hold yet with the option off and on; needs the engine-mongodb
package with the record-member fix).

#### SaveStreamDataInArchiveNode

Persists entity data to CrateDB time-series database.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | EntityUpdateInfo collection path |
| `Origin` / `ManualReason` / `ManualReasonAttributePath` / `ManualReasonPath` | | See *Origin of archive rows* above |

**Stored Data**:
- Timestamp (entity change time or external timestamp)
- RtId (entity identifier)
- RtWellKnownName (semantic name)
- CkTypeId (type identifier)
- Attributes (entity field values)

#### SaveTimeRangeStreamDataInArchiveNode (`SaveTimeRangeStreamDataInArchive@1`)

Writes rows that **already carry an `rtid`** to a windowed (`TimeRangeArchive`) archive. The window
boundaries are read from the attribute paths named by `FromAttributePath` / `ToAttributePath` and
removed from the attribute set so they do not reappear as user columns; a row without a usable
window is skipped with a debug note.

Before inserting it runs an **orphan guard**: the distinct source rtIds of the batch are grouped by
CkTypeId and looked up, and the whole insert is refused naming the missing ids. That read uses a
**system** session by decision — under a narrow identity "you may not see it" would read as
"it does not exist" and the node would refuse perfectly good measurements.

`Origin`, `ManualReason`, `ManualReasonAttributePath` and `ManualReasonPath`: see *Origin of archive rows* above.

Use `SaveTimeRangeSeriesInArchive@1` below instead when the pipeline would have to create a runtime
entity per window just to satisfy this node's `rtid` requirement.

#### SaveTimeRangeSeriesInArchiveNode (`SaveTimeRangeSeriesInArchive@1`)

Ingests a whole series of windowed measurements into a `TimeRangeArchive`: **one anchor entity per
series** plus one archive row per value, in a single node.

It replaces a node composition that materialises one runtime entity per measured window
(`CreateUpdateInfo@1` + `CreateAssociationUpdate@1` per window, two wildcard flattens,
`UpdateRtEntityIfNewer@1`, `ApplyChanges@2`) in order to write one row. Measured on a real EDA
replay: 316,268 windows in 4,530 s — 78 rows/s, 12.8 ms per window — with the database nowhere near
the bottleneck. The runtime model only ever needs one anchor per series; on the same corpus that is
16 entities instead of 316,268 candidates, at 0.79 ms per row.

Input shape at `Path`: an array of series objects, each carrying the key fields plus an array of
windowed values at `ValuesProperty`.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | JSONPath to the array of series |
| `ArchiveRtId` | string | Target archive |
| `CkTypeId` | string | CK type of the anchor entities |
| `ValuesProperty` | string | Property on a series holding its array of windowed values |
| `WellKnownNameFormat` | string | Anchor key, e.g. `"{MeteringPointRtId}_{MeterCode}"` — placeholders read series fields |
| `FromProperty` / `ToProperty` | string | Window boundaries on a value |
| `Columns` | list | `{ name, valueProperty, scope }` — `name` is the archive column / attribute path, `scope` is `Value` (default, read per window) or `Series` (read once from the series) |
| `AnchorWindowFromAttribute` / `AnchorWindowToAttribute` | string? | Attribute paths the anchor's own window is written to; the `To` attribute also decides whether an existing anchor is advanced |
| `ParentRtIdProperty` / `ParentCkTypeId` / `ParentAssociationRoleId` | string? | Parent association for newly created anchors — **all three or none** |
| `Identity` | enum | `Caller` (default) / `ServiceAccount` / `System` |
| `Origin` / `ManualReason` / `ManualReasonProperty` | | See *Origin of archive rows* above |

**Order of operations, and why it is load-bearing:**

1. Shape the series (pure `TimeRangeSeriesShaper`) and build the well-known names.
2. Resolve every anchor in **one** query (`FieldIn(RtWellKnownName, …)`).
3. Insert the missing anchors + parent associations, advance the existing ones, commit. A failed
   write aborts the transaction and **throws**.
4. Bulk-insert every value as an archive row.

🔴 That order is what keeps the archive free of rows referencing entities that do not exist: every
`rtid` handed to the archive was either read from the runtime store or written and confirmed. It is
an invariant of the node, **not** a check performed afterwards — the post-hoc orphan guard in
`SaveTimeRangeStreamDataInArchive@1` does not apply, because this node calls `InsertTimeRangeAsync`
directly. The **parent** rtId is parsed from the document and not checked; a pipeline that does not
read it from the store upstream has to establish that itself.

**Ordering between competing deliveries is the archive's job**, via its opt-in
`Archive.ConflictPrecedence` (System.StreamData 1.13.0). Map the ranking columns — a quality code,
the source document's own date — into the archive through `Columns` and declare them as the
archive's precedence keys; the stored value is then independent of the order rows arrive in, for
rows the keys tell apart (of rows equal in every key the later one replaces the stored row).

**Enum columns store the integer CK key, not the name.** Nodes that go through `CreateUpdateInfo@1`
get the mapping for free from `RtPathEvaluator.SetValue`; this node skips the RtEntity round trip and
therefore converts itself, routing through `RtPathEvaluator` on a scratch entity (memoised per
column+value) rather than re-implementing the name→key rule. Without it every write fails on a
CrateDB cast.

Honours dry run (`DryRunHonouredLoadNodes.SaveTimeRangeSeriesInArchive`): the recorded intent carries
the archive, the series and value counts and the anchors that would be written; nothing is persisted.

#### EMailSenderNode

Sends emails with optional Markdown-to-HTML conversion.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Global config reference |
| `ToPath` | string | Recipient email addresses |
| `SubjectPath` | string | Email subject |
| `BodyPath` | string | Email body (supports Markdown) |
| `FromPath` | string | Sender override (optional) |

**Features**:
- SMTP configuration (host, port, SSL)
- Concurrent email limit control (semaphore-based)
- Markdown to HTML conversion
- Multiple recipients support
- **Transient-failure retry**: each send is retried up to 4 attempts with exponential backoff
  (2s → 4s → 8s) on transient SMTP failures (dropped/reset connection, relay throttling closing
  the connection mid-EHLO, socket errors). A fresh `SmtpClient` is created per attempt and the
  backoff is awaited outside the concurrency semaphore. Permanent recipient rejections
  (`SmtpFailedRecipientException`) are not retried. This prevents a single dropped connection
  from failing an entire `ForEach` batch of e-mails when only one message could not be delivered.

#### EMailSenderNode2 (`SendEMail@2`)

Sends an e-mail with any number of attachments, each of which may be linked into the body.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Global config reference (literal only, as in v1) |
| `ToPath` / `CcPath` / `BccPath` | string | Recipient paths |
| `CcAddresses` / `BccAddresses` | string[] | Literal recipients, used INSTEAD of the paths when non-empty |
| `SubjectPath` | string | Email subject |
| `Path` | string | Email body |
| `BodyFormat` | enum | `Markdown` (default, v1 behaviour), `PlainText`, `Html` |
| `BodyFormatPath` | string | Path to a template's `RenderingType`; wins over `BodyFormat` |
| `Attachments` | list | See below |
| `ReplyToPath` / `ReplyToAddress` | string | Reply-To |

Each attachment entry takes `BinaryId` or `BinaryIdPath`, a required `FileName`, an optional
`ContentType` (default `application/octet-stream`), `FileNamePath` / `ContentTypePath` to read
both from the stored binary instead, `ContentId` to make it addressable from the body as
`cid:<id>`, and `Optional` to send the mail anyway when the binary is absent.

**Why v2 exists**: v1 carries exactly one attachment described by four sibling properties and
offers no way to reference it from the body, so a billing dispatch spends its only slot on the
invoice PDF and cannot also show the community logo. An image pointed at by URL is
refused by the asset service without a bearer token the mail client does not have, and a `data:`
URI is stripped by Outlook and Gmail — a `cid:` reference backed by a `LinkedResource` is the
only shape that renders.

**Behaviour worth knowing**:
- An inline entry is fetched **only when the rendered body addresses its content id**, so a
  pipeline may attach a logo unconditionally without every mail paying for it. The body is
  rendered before attachments are resolved for this reason.
- An optional inline entry that is missing has its `<img>` stripped from the HTML, so the
  recipient sees nothing rather than a broken image, and a warning is logged.
- `FileName` / `FileNamePath` apply to **file** attachments only. A linked resource carries no
  `Content-Disposition` and is identified by its content id alone.
- A `text/plain` alternative is emitted beside the HTML (v1 sent HTML alone), with `cid:` image
  markup removed — no text-only reader can resolve it.
- The Markdig pipeline deliberately drops `GenericAttributesExtension`, which would read a
  trailing `{...}` as HTML attributes and turn an unfilled `${customer.iban}` into a bare `$`.
- Retry, backoff and the concurrency semaphore behave as in v1; the retry additionally rewinds
  linked-resource streams, not just attachment streams.

#### PostgreSqlWriteNode

Upserts or deletes rows of an external PostgreSQL table (`PostgreSqlWrite@1`, package `Meshmakers.Octo.Sdk.PostgreSqlNodes` of the communication SDK).

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Name of a `System.Communication/PostgreSqlConfiguration` (host, port, database, user, password, TLS mode) |
| `Table` | string | `table` or `schema.table`, case-sensitive |
| `Operation` | enum | `Upsert` or `Delete`; required |
| `Path` | string | The rows: an array is one batch in one transaction, an object is one row |
| `KeyColumns` | list | Columns that identify a row; for `Upsert` the table needs a unique index on exactly these |
| `Columns` | list | `column` plus either `value` (constant) or `valuePath` (relative to the row), optionally `dbType` (cast) |

```yaml
  - type: PostgreSqlWrite@1
    path: $.customers
    serverConfiguration: crm-database
    table: sales.customer
    operation: Upsert
    keyColumns: [customer_no]
    columns:
      - column: customer_no
        valuePath: $.number
      - column: name
        valuePath: $.name
      - column: source
        value: OctoMesh
```

- All rows commit together. On an error the batch is rolled back and the execution fails; the error names SQLSTATE, column, constraint and row index and is built without row values (limits for constraint names chosen by a trigger: `octo-communication-sdk/docs/postgresql-write.md`).
- A missing or null value is written as NULL; a key column without a value fails before the connection is opened. An empty array does nothing.
- `Delete` uses only the key columns; a row that does not exist is no error.
- When a batch holds one key twice, the last row wins.
- Each execution opens its own connection. Pass the rows as one array instead of running the node per element of a `ForEach@1`.
- Honours dry run: nothing is written and no connection is opened.

#### SftpUploadNode

Uploads files to an SFTP server. Supports both binary files from MongoDB storage and string content (e.g., CSV) from the pipeline data context.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Global config reference for SFTP server |
| `RemoteDirectory` | string | Target directory on the SFTP server |
| `ConnectRetry` | object | Attempts and waits for opening the session when the server refuses or drops the connection attempt; see [Connection retry](#connection-retry-connectretry). Absent: one attempt |
| `FileName` | string | Static file name (required: set `FileName` or `FileNamePath`) |
| `FileNamePath` | string | Dynamic file name from data context (required: set `FileName` or `FileNamePath`; takes precedence over `FileName`) |
| `FileRtId` | string | Static RtId of binary file (content source; exactly one source required) |
| `FileRtIdPath` | string | Dynamic RtId path in data context (content source; takes precedence over `FileRtId`) |
| `Path` | string | Data context path for string content (content source; exactly one source required) |
| `Encoding` | string | Encoding for string content (default `utf-8`; e.g. `windows-1252`, `iso-8859-1`). Validated when the pipeline configuration is bound — unknown names and byte-order-sensitive encodings (`utf-16*`, `utf-32*`) fail the deployment. Binary sources are uploaded byte-for-byte regardless. |
| `OnEncodingError` | enum | `Replace` (default): each unencodable character becomes one `?` and a warning lists the offending code points. `Fail`: the upload aborts before any data reaches the target. |

**Configuration rules**:
- You **must** configure a file name using either `FileName` (static) or `FileNamePath` (dynamic). If both are set, `FileNamePath` takes precedence.
- You **must** configure **exactly one** content source:
  - Binary content: `FileRtId` (static) or `FileRtIdPath` (dynamic).
  - String content: `Path` (data context path for the file contents).
- Providing no content source or both binary and string sources will cause a validation error at runtime.

**Features**:
- Password and private key authentication (at least one must be configured)
- Concurrent connection limit control (semaphore-based, thread-safe)
- Automatic remote directory creation
- Binary file upload from MongoDB large binary storage
- String content upload as file (e.g., CSV data)
- File name sanitization to prevent path traversal
- Optional host key pinning via `HostKeyFingerprint` in the server configuration

##### SFTP server configuration entry

All four SFTP nodes resolve their connection from the same global configuration entry:

```json
{
  "Host": "sftp.example.com",
  "Port": 22,
  "Username": "user",
  "Password": "...",
  "PrivateKey": "-----BEGIN OPENSSH PRIVATE KEY-----...",
  "PrivateKeyPassphrase": "...",
  "MaxConcurrentConnections": 3,
  "ConnectTimeoutSeconds": 30,
  "OperationTimeoutSeconds": 600,
  "WaitForSlotTimeoutSeconds": 300,
  "HostKeyFingerprint": "kSuxKMWLxOLE3nn3TxmXvJvI7NrHkGDhAo9SPHt9YQg"
}
```

`Password` or `PrivateKey` must be set. `MaxConcurrentConnections` bounds how many sessions are open against that server at a time; the counters live on the ETL context, so a redeployed pipeline picks up a changed limit.

> **The last four keys are not usable yet.** The CK type `System.Communication/SftpConfiguration` declares only `Host`, `Port`, `Username`, `Password`, `PrivateKey`, `PrivateKeyPassphrase` and `MaxConcurrentConnections`, and it is `isFinal`, so no subtype can extend it. An attribute the type does not declare never reaches the serialized entity the adapter reads, so `ConnectTimeoutSeconds`, `OperationTimeoutSeconds`, `WaitForSlotTimeoutSeconds` and `HostKeyFingerprint` stay at their defaults no matter what is written into the entry. **Today's effective behaviour is therefore: any host key is accepted, no per-request timeout, and an unbounded wait for a free slot** — the same behaviour as before these options existed. They become live once the CK type in `octo-communication-controller-services` declares them as optional attributes (a CK version bump and a catalog release); the adapter side is complete and waits on that. `MaxConcurrentConnections` took exactly this route.

The values mean, once they are reachable:

- `ConnectTimeoutSeconds` — seconds to wait for the connection to be established. Zero keeps SSH.NET's default of 30 seconds.
- `OperationTimeoutSeconds` — seconds SSH.NET waits on **one protocol request**, not on a listing, download or upload as a whole. A transfer is many requests, so a server that answers each one slowly stays inside the limit however long the file takes; what the value stops is a request that never comes back. Zero keeps SSH.NET's default of no limit at all, where one stalled request holds the concurrency slot until the process restarts.
- `WaitForSlotTimeoutSeconds` — seconds to wait for a free slot of `MaxConcurrentConnections` before failing. Zero waits indefinitely.
- `HostKeyFingerprint` — SHA-256 fingerprint of the expected host key, non-padded base64 exactly as `ssh-keygen -lf` prints it, with or without the `SHA256:` prefix. When set, a server presenting a different key is refused. When absent, any host key is accepted.

All three timeouts are rejected when the settings are resolved if they are negative or beyond 2 147 483 seconds (about 24.8 days), which is the largest millisecond count the underlying timers accept.

##### Connection retry (`connectRetry`)

All four SFTP nodes take the optional `connectRetry`. It belongs to the node, not to the server configuration entry: two nodes against the same server can retry differently, and a `connectRetry` key written into the entry is not read.

```yaml
  - type: SftpUpload@1
    serverConfiguration: sftp-server-1
    remoteDirectory: /in
    fileNamePath: $.fileName
    path: $.content
    connectRetry:
      maxAttempts: 3          # 1 to 10; 1 (the default) means no retry
      backoffBaseSeconds: 10  # waits 10 s, then 20 s
```

| Member | Type | Description |
|--------|------|-------------|
| `maxAttempts` | int | Total connection attempts of one node execution, 1 to 10. Default 1: one attempt, exactly the behaviour before the option existed |
| `backoffBaseSeconds` | number | The wait after attempt n is `backoffBaseSeconds * 2^(n - 1)` seconds, at most 60 s per wait; 0 retries without waiting. Default 1 |

A value out of range (`maxAttempts` below 1 or above 10, a `backoffBaseSeconds` that is negative or not a finite number) fails when the pipeline is loaded, naming the member. A member left out or set to null takes its default, so `connectRetry` without `maxAttempts`, an empty `connectRetry: {}` included, leaves one attempt. The shape is the one of `MakeHttpRequest@1`'s `retry`; unlike there, `maxAttempts: 0` is refused rather than read as 1, a `backoffBaseSeconds` that is not a finite number is refused as well, and a value out of range fails when the pipeline is loaded rather than when the node runs.

**What is repeated**: a failure of the connection attempt itself - whatever SSH.NET's `Connect` raises, except for a refused host key and a blank host: authentication refused (`Permission denied`), subsystem or channel refused, connection refused, reset or dropped, a connect timeout. A permanent mistake that only shows while connecting - a wrong password or user name, a host name that does not resolve, a handshake that can never succeed - is repeated as well and costs the full waits, since it cannot be told apart from a passing refusal.

**What is not repeated**: a host key that `HostKeyFingerprint` refuses, whatever SSH.NET raises for it (the same server presents the same key again, and a refused key is a security signal); a configuration mistake found before connecting (`MaxConcurrentConnections` not positive, key material that cannot be read, a missing or invalid server configuration entry); any failure against an empty or blank host name, a mistake SSH.NET finds only while connecting (for an empty host `Connect` raises an `ArgumentException`), thrown as it came; a wait for a free slot that runs into `WaitForSlotTimeoutSeconds` (a sign of stalled transfers or a limit set too low, and repeating it would multiply the configured wait) - between two attempts it ends the call with the slot error, and the earlier refusals are in the warnings only; a cancellation; every failure after the session is open - the node never repeats a listing, a download, an upload or a delete.

**Slots**: every attempt takes a slot of `MaxConcurrentConnections` and hands it back as soon as it failed, before the wait, so other executions against the same server go on meanwhile. The slot counters belong to the pipeline's registration: after a redeploy an execution that is still retrying keeps counting on the old one while the new registration counts on its own, so for the remaining retry time each can hold up to `MaxConcurrentConnections` connections to the same server.

**Logging and the final error**: with more than one attempt, every failed connection attempt logs one warning - attempt number, the number of attempts, the server configuration name and the type of the failure (for a `SocketException` also its socket error, such as `ConnectionRefused`), never the failure text, a host or a credential. N attempts that all fail log N warnings; a failure that is not repeated ends the call after its own warning, and a configuration failure before any connection (key material) logs none. When the last attempt failed, the node fails with its usual message - `Cannot list directory via SFTP: ...`, `Cannot download file via SFTP: ...`, `Cannot upload file via SFTP: ...`, `Cannot delete file '...' via SFTP: ...` - around `SftpConnectFailedException`, whose text names the number of attempts and the type and text of the last failure, masked by the node's secret registry: the session factory registers the entry's password, private key and passphrase there itself, as the resolver does, and the registry masks a value of four characters or more wherever it appears and a shorter one only where it is the whole text. The inner exception is the last failure itself, or the registry's redacted copy when a registered value appears in it. Without the option nothing of this applies: no warning, no wait, and the failure reaches the node as before.

**Time**: the longest time one node execution can spend connecting is the sum of its waits, plus `maxAttempts` times the time one attempt can take, plus the wait for a free slot before every attempt. One attempt that stalls ends at the connect timeout - `ConnectTimeoutSeconds`, SSH.NET's 30 s while it is 0 - and SSH.NET applies that timeout to every step of the handshake that waits for the server, the socket connect and the opening of the SFTP channel among them, so a server that stalls at several steps can make one attempt last longer. These bounds cover an attempt that fails or times out while the connection is being established; a server that completes the handshake and accepts the SFTP subsystem but never answers its first requests (the protocol version, then the working directory) is bounded only by `OperationTimeoutSeconds`, as before this option, and not at all while it is 0. The wait for a free slot is bounded by `WaitForSlotTimeoutSeconds` and unbounded while it is 0. All three timeouts are settings of the server configuration entry and 0 by default; the note on the entry's keys above says which of them an entry can carry. Examples, for a server that refuses or stalls at one step every time, with `ConnectTimeoutSeconds` at 0:

| `maxAttempts` / `backoffBaseSeconds` | Waits | Attempts (30 s each) | Longest time, without slot waits |
|--------------------------------------|-------|----------------------|----------------------------------|
| 3 / 10 | 10 s + 20 s = 30 s | 90 s | 2 min |
| 5 / 10 | 10 + 20 + 40 + 60 = 130 s | 150 s | 4 min 40 s |
| 10 / 60 | 9 x 60 s = 540 s | 300 s | 14 min |

A refusal that comes back at once (a closed port, a dropped connection, a refused login) costs the waits and next to nothing per attempt. The figure is per node execution: a `ForEach@1` with one SFTP node per element can retry once per element, so a run over many elements against a refusing server takes that many times longer. `SftpUpload@1` obtains its content once, before connecting, and a retry does not fetch it again: string content is encoded in memory, while the stream of a binary source is opened before connecting and read only during the upload, so it stays open while the node retries - keep the total retry time of binary uploads short.

**Cancellation**: a token given to the session factory is honoured before every attempt (the wait for a free slot) and during the waits between attempts. A running attempt is not interrupted - SSH.NET's synchronous `Connect` takes no token - so an attempt that succeeds returns its session; with more than one attempt, one that fails after the token was cancelled logs its warning and ends the call without a wait: while an attempt is left, with an `OperationCanceledException` that carries that failure, or its redacted copy, as inner exception; on the last attempt with `SftpConnectFailedException`; and a failure that is not repeated is thrown as it came (a refused host key as the host key error). A cancellation during a wait - for a free slot or between attempts - ends the call with the cancellation alone. The nodes hand the factory no token - the pipeline gives them none - so nothing cuts a retrying node execution short: when the adapter shuts down or the pipeline is redeployed while a node waits or connects, that execution goes on until it connects or its attempts are used up (see **Time**), unless the process ends first.

**Account lockout and address bans**: every attempt that reaches the server's authentication is a login. A server that locks an account after a number of failed logins counts each refused attempt of every node execution, so `maxAttempts` times the number of executions in a run can reach such a limit quickly when the password is wrong. A server that bans an address after failed logins blocks every pipeline behind the same outgoing address, and the dropped connections that follow are repeated as well. The waits have no jitter, so executions that failed together retry together. Keep `maxAttempts` small where the server has such a policy.

#### SftpDeleteNode

Deletes exactly one file from an SFTP server: it removes the file `SftpDownload@1` read, once the content has been processed.

| Parameter | Type | Description |
|-----------|------|-------------|
| `ServerConfiguration` | string | Global config reference for SFTP server |
| `RemotePath` | string | Static remote path (set this or `RemotePathPath`) |
| `RemotePathPath` | string | Data context path resolving to the remote path; takes precedence over `RemotePath` |
| `ConnectRetry` | object | Attempts and waits for opening the session when the server refuses or drops the connection attempt; see [Connection retry](#connection-retry-connectretry). Absent: one attempt |
| `OnMissingFile` | enum | `Fail` (default): a file that is not there any more fails the node. `Ignore`: log a warning and continue |
| `ExpectedLength` / `ExpectedLengthPath` | long / string | Length of the file as it was listed - the `length` of an `SftpList@1` element - statically or from the data context (the path takes precedence). Not set by default |
| `ExpectedLastWriteTimeUtc` / `ExpectedLastWriteTimeUtcPath` | string / string | Last write time of the file as it was listed - the `lastWriteTimeUtc` of an `SftpList@1` element, in the form that node writes: `yyyy-MM-ddTHH:mm:ss`, seven fractional digits and `Z` (zero to seven are accepted). Not set by default |
| `OnIdentityMismatch` | enum | `Fail` (default): a file under the listed name that is no longer the listed one fails the node. `Warn`: log a warning and continue. The file stays under its name, untouched, in both cases. `Warn` without an expected identity is refused |

**Features**:
- One session per file, meant to run inside a `ForEach@1` over an `SftpList@1` result, the same wiring `SftpDownload@1` uses - `remotePathPath` names the loop's `keyPath`, which defaults to `$.key`
- Honours dry run: the intent is recorded with host, port, user, path and the missing-file mode, and nothing is deleted. With an expected identity the intent also carries `expectedLength`, `expectedLastWriteTimeUtc` and `onIdentityMismatch`
- `OnMissingFile: Ignore` is what a repeated run wants: the goal state is that the file is gone, and whether this node removed it or someone else already did makes no difference to that. The default is the strict reading, so a pipeline states the tolerance rather than inheriting it. The tolerance covers what the server reports as a missing path; a server that answers with a generic failure instead is not distinguishable here and surfaces as a delete failure
- A path ending in `/` is refused before connecting: this node deletes a file, not a directory
- Deletion goes through the same session factory as the other SFTP nodes, so the per-server concurrency limit and the host key check apply here as well

##### Deleting only the file that was listed

Between the listing and the delete, a sender can deliver a new file under the same name. Without an expected identity the node deletes whatever carries the name at that moment, including a file nobody has processed. With `ExpectedLength` and `ExpectedLastWriteTimeUtc` (each statically or through its `...Path` property) the node deletes the file only while it is still the file that was listed:

1. Read length and last write time under the listed name. Missing: `OnMissingFile`, as without the identity. Different, or a directory: nothing is moved, the file stays under its name and `OnIdentityMismatch` decides.
2. Only when they match: move the file to `<directory>/.<name>.sftpdelete-<32 hex digits>`, a name no other writer uses - with `posix-rename@openssh.com` where the server offers it (one atomic `rename(2)`), otherwise with the plain SFTP rename.
3. Read length and last write time of the moved file again and delete it there when they still match.

Nothing is ever renamed back. Whatever arrives under the listed name after step 2 is a different file and is never touched, and no step writes to the listed name, so a newer file there cannot be replaced on any server. A file that arrives in the few requests between step 1 and step 2 is moved with the name (SSH.NET resolves both paths with `REALPATH` before it sends the rename, and once more for the plain rename where the server does not offer the POSIX one); step 3 sees that it does not match and leaves it under the temporary name, unread.

| Case | Left on the server | Node |
|------|--------------------|------|
| Identity matches | Nothing | Deletes, continues |
| Different length or time (delivered again before the run), or a directory | The file, under its name, untouched | `Fail`: fails naming both identities. `Warn`: warns, continues |
| Delivered again after the move | The new file, under its name | Deletes the listed file, continues |
| Replaced between the check and the move, or a server whose rename changes length or time | Under the temporary name: the replacement, unread, or the listed file | Fails naming both paths and both identities, whatever `OnIdentityMismatch` says; it says to compare the file with what the run processed before deleting it |
| Reading the identity under the listed name fails | Unchanged | Fails as a delete failure |
| The move is refused (no permission to rename, a name the server cannot hold with the temporary suffix, any other refusal) | Unchanged | Fails, nothing deleted; names the likely causes, the temporary path and the listed identity |
| The move was carried out, but its answer was lost | The file, under the temporary name | Fails as above, which names the temporary path for this case |
| Reading the moved file fails, or the connection breaks there | The file, under the temporary name | Fails naming both paths and the listed identity: whether it is the listed file is unknown |
| Deleting the moved file fails, or the connection breaks there | The file, under the temporary name, unless the server deleted it before the answer was lost | Fails naming both paths: it is the listed file, and deleting it there finishes the step |
| The file is missing, or disappears after the check | Nothing | `OnMissingFile`, unchanged |

`Warn` is meant for a file that stays under its own name: the next listing offers it again. A file under the temporary name needs a person, which is why those cases fail regardless. `SftpList@1` does not offer it as a delivery - `*` and `*TXT*` included - unless the pattern contains `.sftpdelete-`; every other listing of the directory warns about it (see `SftpListNode`). `filePattern: .*.sftpdelete-*` lists such files; the original name sits between the leading dot and `.sftpdelete-`. The failed run says what is under the temporary name and what is safe to do with it; a file goes back under the listed name only while that name is free.

**Requirement on the server**: the account needs the right to rename and to delete files in the file's directory, a rename has to keep a file's length and last write time, and the listing and the read of a single file (`SSH_FXP_LSTAT`) have to report the same length and last write time. Without the right to rename, every run with an expected identity fails at the move and deletes nothing. A server whose rename changes either value fails every run in step 3 and leaves every file under the temporary name; one whose listing and single-file read disagree finds a mismatch in step 1 on every run and deletes nothing. Both measured servers meet all three. Check them with one file on the target server before the first live delete.

**Values are checked before connecting**, in a dry run as well: length and time go together (one without the other is refused), a path that is set decides alone (an empty or blank text, or a path that resolves to nothing, is refused, never read as "no check" or replaced by the static value; a key written without a value - `expectedLengthPath:` - or as `~` or `null` is YAML null, the same as leaving the key out, so write both keys with a value or neither), `onIdentityMismatch: Warn` needs an identity (without one nothing would be compared and the file would be deleted without a check, so it is refused, also when both keys are YAML null; `Fail` cannot be told from the default and stays accepted), the length is a JSON integer or a string of digits and at least zero (reals, signs and spaces are refused), and the time has exactly the shape above (no time without `Z`, no lower-case `z`, no offset such as `+00:00`, no eighth fractional digit) and is not `0001-01-01T00:00:00Z`: `SftpList@1` writes that time for every file of a server that reports no last write time, so it would leave the length as the only check. The time is read from the data context as text, so it reaches the node as `SftpList@1` wrote it. A refused value is shown in the message; a text longer than 32 characters - longer than any valid value - is named by its length only. A misspelled option name fails when the pipeline loads, so a typo cannot switch the check off.

**Measured against OpenSSH 8.4p1 and SFTPGo 2.7.5** (integration tests `SftpDeleteIdentityIntegrationTests`): on both, the listing and the check report the same length and last write time to the tick, in whole seconds, and the move keeps both. OpenSSH offers `posix-rename@openssh.com`; SFTPGo does not, so there the move uses the plain rename. A symbolic link under the listed name: on OpenSSH every request resolves the link first (SSH.NET sends `REALPATH`), so the check, the move and the delete address the link's target. The target normally differs from what the listing reported for the link, whose length is the length of the link text, so nothing is moved; where it has the same length and second, the target is moved and deleted and the link stays behind, as the plain delete without an identity removes the target too. On SFTPGo the check, the move and the delete address the link, so the link is deleted and its target stays.

**Limits**:
- The identity is length and last write time; the content is not compared. A file replaced by one of the same length with the same last write time - SFTP version 3 reports whole seconds - reads as the file that was listed and is deleted.
- A file under the temporary name is not recovered by a later run: listings whose pattern does not contain `.sftpdelete-` skip it and warn about it, the failed run names it, and a person deals with it.
- The temporary name adds 45 ASCII characters to the file name. A file whose name the server cannot hold with that addition fails at the move on every run and is not deleted. Both measured servers hold 255 bytes in a name, so the limit there is a file name of 210 bytes in UTF-8: 210 characters of ASCII, fewer with characters beyond it.
- Where a server offers no `posix-rename@openssh.com`, the move is the plain rename, and whether that is one atomic step depends on the server. OpenSSH, for one, implements the plain request with `link()` and `unlink()`, where a file that replaced the listed name exactly between the two would be removed; that is why the node uses the POSIX request wherever it is offered, as OpenSSH does.
- With `Warn` the chain continues, and the nodes after this one cannot tell a file that was kept from one that was deleted.

```yaml
  - type: ForEach@1
    iterationPath: $.files
    keyPath: $.current
    targetPath: $.loopResult
    maxDegreeOfParallelism: 1
    transformations:
      # ... process the file ...
      - type: SftpDelete@1
        serverConfiguration: sftp-server-1
        remotePathPath: $.current.fullPath
        expectedLengthPath: $.current.length
        expectedLastWriteTimeUtcPath: $.current.lastWriteTimeUtc
        onMissingFile: Ignore
```


### Trigger Nodes

Trigger nodes initiate pipeline execution in response to events.

#### FromHttpRequestNode

Triggers pipeline via HTTP requests.

| Parameter | Type | Description |
|-----------|------|-------------|
| `Path` | string | HTTP endpoint path |
| `Method` | enum | HTTP method (GET, POST, PUT, DELETE) |

**Features**:
- Dynamic route registration
- Request body/query/header parsing
- JSON and multipart form-data support
- Base64 encoding for binary data
- File upload handling

**Body by Content-Type** (`HttpRouteService.SendRequestAsync`, octo-communication-sdk `Sdk.Common.Web/HttpTriggers`):

| Content-Type | `FromHttpRequest@1`, `FromTeamsBot@1` | `FromHttpRequest@2` |
|---|---|---|
| exactly `application/json` | parsed JSON | parsed JSON |
| `application/json` with parameters (`; charset=utf-8`, the .NET `HttpClient` default), `application/*+json` | text, with `contentType` and `contentLength` | parsed JSON; a body that is no valid JSON stays text with `contentType` and `contentLength` |
| exactly `text/plain` | text | text |
| `multipart/form-data` | `files`, `formData`, `contentType` | same |
| other text types (`text/*`, XML, ...) | text, with `contentType` and `contentLength` | same |
| anything else | base64 with `bodyEncoding: base64`, `contentType`, `contentLength` | same |

Version 2 compares the media type without its parameters (RFC 9110, section 8.3.1) and case-insensitively
(`HttpRouteOptions.ParsesJsonMediaTypes`, `HttpRouteService.IsJsonMediaType`); version 1 and `FromTeamsBot@1`
keep their released exact comparison. Tests: `FromHttpRequestJsonMediaTypeTests`.

**Request Input Structure**:
```json
{
  "path": "...",
  "method": "...",
  "body": "...",
  "query": {...},
  "files": [...],
  "formData": {...}
}
```

**Response contract**: the HTTP response is the final pipeline data root minus the
request envelope. `HttpResponseGuard` (octo-communication-sdk, `src/Sdk.Common.Web/HttpTriggers/HttpResponseGuard.cs`,
internal) runs in `HttpRouteService.SendRequestAsync` just before the response is written, so
`FromHttpRequest@1`, `FromHttpRequest@2` and `FromTeamsBot@1` are covered alike and nodes stay unchanged:

- The reserved request keys are removed from the top level of an object response: `path`, `method`,
  `principal`, `headers`, `body`, `bodyEncoding`, `query`, `files`, `formData`, `contentType`,
  `contentLength`.
- A value that is a whole copy of this request's `headers` or `principal` object is removed wherever it
  sits, also inside arrays produced by a ForEach.
- A single field the author maps on purpose (e.g. `$.principal.email` into `$.createdBy`) stays: it is
  the author's explicit output. The guard stops the accidental echo; it does not defend against an
  author who may write pipelines.
- Non-object responses, `null` (empty `200`) and the error bodies are unchanged; a shaped response without
  reserved keys is byte-identical.
- There is no switch that re-enables the echo. Use the pipeline debugger (data per node) to inspect a run.
- A removal is logged once per route and key set (key names and locations, never values).

Security change with a compatibility note: a pipeline that answered with its unshaped data root now loses
the request envelope; a caller that read echoed request data from the response must take it from its own
request. `Project@1` with `clear: true` stays advisable so intermediate results are not returned either.
No CK model or blueprint is affected.

#### FromWatchRtEntityNode

Triggers when entities are created, updated, or deleted.

| Parameter | Type | Description |
|-----------|------|-------------|
| `CkTypeId` | string | Entity type to monitor |
| `RtId` | string | Specific entity (optional) |
| `UpdateTypes` | enum | Insert, Update, Delete, Replace |
| `FieldFilters` | ICollection | Filter by field values (post-update) |
| `BeforeFieldFilters` | ICollection | Filter by previous values (pre-update) |

**Features**: Real-time MongoDB change stream monitoring.

#### FromExecutePipelineCommandNode

Triggers via command bus (the event hub's RabbitMQ command consumers).

**Features**:
- Command consumer registration
- Queue-based message handling
- Async command processing
- Response callback mechanism

#### FromPipelineTriggerEventNode

Cron / scheduled trigger. The communication controller (`TriggerManagementService.UpdateScheduleAsync`)
registers one Hangfire recurring send per (trigger, pipeline); each tick lands in the durable queue
`{instancePrefix}octo::bot::pipeline-trigger-{tenant}-{pipelineRtId}`, which this node consumes.

**Backlog coalescing and no overlap.** The queue keeps buffering while the adapter is down or
hibernated (OnDemand), and the consumer used to take the whole backlog at the hub's default prefetch
(processor count × 2) — in a test environment an hourly "Recompute Category Actuals" ran 20× in parallel after a
~20 h outage. The node now registers its consumer with `RoutedEventConsumerOptions.LatestOnly`
(DistributionEventHub): prefetch 1, concurrency 1, and a delivery is only acknowledged while newer ticks
are waiting (passive queue declare → `message-count`). Result: a backlog of N ticks → one run with the
newest tick (the log line names the number of coalesced ticks), ticks during a run → one follow-up run,
never two runs of the same pipeline through this trigger at once.

- Opt-out: node property `allowConcurrentExecution: true` restores the old behaviour (every tick, possibly
  in parallel).
- Scope: per adapter process. Two replicas consuming the same trigger queue can still overlap.
- Interplay with `octo.pipeline.cron.missed_executions` (controller): the gauge counts fire times
  after the last recorded execution start, so a coalesced backlog clears it with the one run, exactly as
  the previous burst did. A skipped tick is always older than the run that replaced it.
- Unknown backlog (broker error) fails open: the tick is executed.

**`concurrency` (opt-in).** Latest-only keeps only the ticks of this trigger apart. With the setting `concurrency` a tick
also respects manual runs, other triggers and other pipelines of its group; the consumer stays latest-only. The rules are
in `docs/run-concurrency.md` of octo-communication-sdk, what is special here:

- `Coalesce` is possible on this trigger only. A tick during an active run is acknowledged at once and noted as one run
  after it.
- `Wait`: the tick stays unacknowledged while it waits. When the pipeline is deployed again, `StopAsync` releases the
  handler, so the endpoint can stop, and the start goes on waiting in the process (`KeepWaitingAsync`). It runs with the
  new definition and its settings, `maxWait` is not reset. If the new definition has no cron trigger or the pipeline is
  removed, the tick is dropped and reported as a failed run (`PIPELINE_RUN_TRIGGER_GONE`).
- When the adapter process stops (`ApplicationStopping`), a waiting tick is sent back to its queue and acknowledged after
  the broker has confirmed it. If that fails, it is reported as a failed run.
- Limits: a kept tick is lost when the process ends hard before its run. A tick that fired before its trigger was disabled
  still runs, because the adapter does not know the state of the schedule.
- `allowConcurrentExecution: true` together with `concurrency` is refused at deployment.

`FromEmail@1`, `FromMicrosoftGraphEmail@1`, `FromMicrosoftGraph@1`, `FromSignal@1`, `FromTeamsBot@1` and
`FromSendNotification@1` do not support `concurrency` yet: the deployment is refused with
`PIPELINE_CONCURRENCY_NOT_SUPPORTED`. They do not tell a refused start from a failed run, so a mail or message could be lost
or imported twice, and a refused notification run could start later after all. `TriggerConcurrencySupportTests` fails for a
new trigger until it is decided; the table of all triggers is in `docs/run-concurrency.md` of octo-communication-sdk.

**Operations: no queue migration.** Nothing about the queue declaration changes — prefetch is channel
QoS, the rest is decided in-process — so existing trigger queues (declared durable, classic, without
arguments by both the Hangfire producer and the adapter) are reused as they are; there is no
`PRECONDITION_FAILED`, no `-v2` queue and no RabbitMQ policy required. Rollout = DistributionEventHub
package → this adapter release. Backlogs that exist at upgrade time are coalesced on the first start of
the new adapter. An optional broker policy (`max-length: 1`, `overflow: drop-head` for
`^.*octo::bot::pipeline-trigger-`) would additionally cap the stored backlog, but is not needed for
correctness, would also drop ticks of pipelines that opted out, and must be combined with any other policy on those queues (one policy per queue applies).

#### FromSendNotificationNode

Triggers on notification events for notification processing workflows (e.g. the identity mailer pipeline that
delivers OTP, welcome and password-reset mails).

**Command consumer: exclusive by design.** The node registers one endpoint per data flow,
`{prefix}-octo::com-controller::send-notification-pipeline-{tenant}-data-flow-{dataFlowRtId}`, with
`CommandConsumerOptions.ExclusiveByDesign(FromSendNotificationNode.ExclusiveByDesignReason)` (an event hub option, same pattern as the SDK trigger nodes), so registering the pipeline logs no deprecation
warning; the reason is logged at Debug. Topology and queue are unchanged (classic exclusive, non-durable, auto-delete).

Why exclusive and not shared: no sender addresses this endpoint by name. identity-services
(`NotificationEmailOtpDeliveryChannel`) and common-services (`NotificationService`) **publish**
`SendNotificationsRequest`, and the classic queue receives it through the binding to the message-type exchange that the event hub's
consume topology keeps (the same binding as under MassTransit, so processes of both releases interoperate). Exclusive by design keeps that binding; the plain shared options switch the consume
topology off (and exclusive by design refuses `ConfigureConsumeTopology`), so a move to shared belongs with a change
of the publishers, not here. A second adapter replica stays a hot standby, as before.

**Tenant guard.** Because the publishers publish to the `SendNotificationsRequest` message-type exchange,
every FromSendNotification queue on the broker receives the requests of **all** tenants — the tenant in the queue name
has no routing effect. The handler therefore compares `message.TenantId` with the pipeline's tenant
(`ITriggerContext.TenantId`, case-insensitive) first. A foreign request is dropped: the pipeline is not started, no
response is sent, the handler returns normally so the message is acknowledged, and one WARN is logged with the two
tenant ids only (never recipients, subject or body). Consequence for operators: the mailer pipeline must run in the
same tenant whose identity/common services issue the mail; a central mailer in another tenant no longer delivers
foreign tenants' mails. Residual: the payloads still *reach* every adapter process that runs such a pipeline (fan-out
by type); per-tenant routing (tenant-routed exchange, routing key = tenant id) is planned. Tests:
`FromSendNotificationNodeTests` (foreign tenant → no pipeline start, WARN without payload; own tenant in any casing →
pipeline starts).

Tests: `tests/MeshAdapter.Sdk.Tests/Nodes/Trigger/FromSendNotificationCommandConsumerTopologyTests.cs` (options handed
to `IEventHubControl`; the node against the event hub's real `IEventHubControl` with a fake bus: no deprecation
warning, reason logged, classic queue name, consume topology not switched off; control: a classic registration warns).

#### FromEmailNode

Triggers on incoming emails for email-driven workflows.

---

## Core Services

### MeshEtlContext

**File**: `src/MeshAdapter.Sdk/Services/MeshEtlContext.cs`

The ETL context providing access to repositories and pipeline state.

| Property | Description |
|----------|-------------|
| `TenantRepository` | MongoDB tenant data access |
| `TenantId` | Current tenant identifier |
| `PipelineExecutionId` | Unique execution GUID |
| `ExternalReceivedDateTime` | External system timestamp |
| `GlobalConfiguration` | Pipeline-wide config access |
| `PipelineExecutionResult` | Result of this run (`OutputData`), set by `SetPipelineExecutionResult@1`; null when it set none |
| `Properties` | Dictionary shared by all runs of the pipeline registration, only for limits and statistics |

### HttpRouteService (SDK)

**File**: `src/Sdk.Common.Web/HttpTriggers/HttpRouteService.cs` in octo-communication-sdk (`IHttpRouteService`);
`FromHttpRequest@2` (`FromHttpRequestNode2`) is in the same folder, its configuration
(`FromHttpRequestNodeConfiguration2`) and the `HttpMethod` enum in `Sdk.Pipeline`
(`EtlDataPipeline/Nodes/Triggers`). `FromHttpRequest@1` and `FromTeamsBot@1` stay in this adapter and publish
their routes through the same service.

Manages dynamic HTTP route registration and request processing.

| Method | Description |
|--------|-------------|
| `CreateRoute()` | Register HTTP endpoint (`HttpRouteOptions`), returns an `HttpRouteHandle`; a duplicate route or a route the caller check refuses throws `HttpRouteException` |
| `RemoveRoute()` | Unregister endpoint |
| `SendRequestAsync()` | Process incoming request |

This adapter plugs its own behaviour into the SDK seams (`Configuration/DependencyInjection/ServiceCollectionExtensions.cs`,
registered before `AddHttpRequestTrigger()`, so the SDK's `TryAdd` defaults stay unused here):

| Seam (SDK) | This adapter | File |
|------------|--------------|------|
| `IHttpRouteCallerCheck` | `IdentityTokenCallerCheck` (bearer token, tenant, roles; see Route Authorization) | `Services/HttpRequests/IdentityTokenCallerCheck.cs` |
| `IHttpRouteAudit` | `TenantEventHttpRouteAudit` (tenant event log; see Route audit) | `Services/HttpRequests/TenantEventHttpRouteAudit.cs` |
| `IHttpTriggerDryRunEndpoints` | `HttpTriggerDryRunEndpoints` | `Nodes/Trigger/HttpTriggerDryRun.cs` |
| `IHttpRouteErrorMapper` | `RuntimeRepositoryHttpRouteErrorMapper` (`RuntimeRepositoryException` → `OperationFailedErrorDto`) | `Services/HttpRequests/RuntimeRepositoryHttpRouteErrorMapper.cs` |

**Supported Content Types** (by trigger version: see FromHttpRequestNode, "Body by Content-Type"):
- JSON (parsed to `JsonNode`)
- Plain text (string)
- Multipart/form-data (files + fields)
- Binary data (base64 encoded)

### MeshContextCreatorService

**File**: `src/MeshAdapter.Sdk/Services/MeshContextCreatorService.cs`

Creates ETL and trigger contexts for pipeline execution.

**Context Creation Flow**:
1. Load tenant repository
2. Load CK cache for tenant
3. Create context with all configuration
4. Return typed context

### MeshAdapterTriggerContext

**File**: `src/MeshAdapter.Sdk/Services/MeshAdapterTriggerContext.cs`

Manages trigger-initiated pipeline execution. Adapter-specific twin of the SDK's
`AdapterTriggerContext`; nothing enforces the parity, so a change to how the SDK host
starts an execution has to be mirrored here by hand.

| Method | Description |
|--------|-------------|
| `StartExecutePipelineAsync()` | Begin pipeline run |
| `EndExecutePipelineAsync()` | Await the run, report status and output data to the controller |

**Dry run**: `ExecutePipelineOptions.IsDryRun` (set by `FromExecutePipelineCommand@1`
from the `ExecutePipelineRequest` the controller sends for
`POST /{tenant}/v1/pipeline/execute?pipelineRtId=<id>&isDryRun=true`) is turned into a
`DefaultPipelineExecutionMode { IsDryRun = true }` on the orchestrator call, which is the only
way it reaches `INodeContext.PipelineExecutionMode` in the nodes. With debugging off on the
pipeline, the registered `IPipelineDebugger` is forced on for that execution so the intents the
dry-run-honouring Load nodes record (`DryRunHonouredLoadNodes`) have somewhere to go; like any
debug-enabled run, that also captures every node's input and output snapshot. Before the fix
the host dropped the flag and the dry-run-honouring Load nodes ran for real in a dry run.
Pinned by `MeshAdapterTriggerContextDryRunTests` (runs `SftpDelete@1` through the real
orchestrator) and the dry-run tests in `MeshAdapterTriggerContextTests` (the orchestrator
contract). **Boundary**: only nodes that check `PipelineExecutionMode?.IsDryRun` suppress
their side effect; every other node (e.g. `MakeHttpRequest@1`) runs for real. The mode is
threaded onto the top-level orchestrator call only: a pipeline started by
`ToPipelineDataEvent@1` / `FromPipelineDataEvent@1` builds its own `ExecutePipelineOptions`
without `IsDryRun`, and the flush sub-pipeline of `BufferData@1` forwards the debugger but not
the mode (both in the SDK), so Load nodes there still run for real.

---

## Pipeline Execution Flow

```
HTTP Request / Event Trigger
        ↓
FromHttpRequestNode / FromWatchRtEntityNode (etc.)
        ↓
MeshAdapterTriggerContext.StartExecutePipelineAsync()
        ↓
Create EtlContext (via MeshContextCreatorService)
        ↓
IEtlDataOrchestrator.ExecutePipelineAsync()
        ↓
Execute Node Pipeline:
  ├─ Extract Nodes (GetRtEntities*, GetAssociationTargets, SftpList, SftpDownload, etc.)
  ├─ Transform Nodes (DataMapping, CreateUpdateInfo, MakeHttpRequest, etc.)
  └─ Load Nodes (ApplyChanges, SaveStreamDataInArchive, EMailSender, SftpUpload, SftpDelete)
        ↓
Return Result / Store in Time-Series / Send Notifications
```

**Note**: The `Properties` dictionary in the context is shared by all runs of the pipeline registration. It is only for
what has to outlive a run, such as limits and statistics. Never put a value of one run there.
The result of a run belongs in `PipelineExecutionResult`.

### Method-invocation marker and the generic-create guard

A run started by the invocation of a Construction Kit method carries `IMeshEtlContext.MethodInvocation`
(`ExecutePipelineMethodInvocation`: `MethodId`, `InvocationId`, `CkTypeId`, `PipelineRtId`), `null` for every other run.
It reaches the context as a constructor argument of `MeshEtlContext` (side channel like `CallerAccessToken`, **not**
in `Properties`): direct path via `ExecutePipelineOptions.MethodInvocation`, lease path via
`LeaseCallerCarryThrough.Apply` (independent of `CallerBindingMode`).

`await GenericCreateGuard.EnsureAllowedAsync(etlContext, ckCacheService, updateInfos)` (`MeshAdapter.Sdk/Common`) refuses an
`Insert` of a type whose method declares `replacesGenericCreate` (own or inherited) unless the marker is present, its
`MethodId` equals the replacing method's qualified id (ordinal) and its `PipelineRtId` equals the running pipeline.
The whole batch is refused before any write with `GenericCreateReplacedByMethodException`
(`Code` = `GENERIC_CREATE_REPLACED_BY_METHOD`, `Refusals` = type, method, cause). Update/Replace/Delete are not
checked; the lookup is memoized per type. `ApplyChanges@1`, `ApplyChanges@2` and `ImportFromExcel` call it: on
the update infos of the batch before the dry-run branch and before the first write. `ImportFromExcel` honours dry runs
(it reports the counts and writes nothing); refusals apply in dry runs. The pipeline run fails; nothing is written. A flag added later takes effect only after the CK cache
reload on `CkModelChanged`. When the tenant CK cache is not loaded (it can be unloaded mid-run), the guard loads it first
and fails closed with `GenericCreateCheckUnavailableException` (`GENERIC_CREATE_CHECK_UNAVAILABLE`, retryable, nothing
written) if that does not work. Chained pipelines (`ToPipelineDataEvent`)
do not inherit the marker and are refused. Rollout: core-libs train, then controller (System.Communication 4.12.0),
then the adapter; no compatibility switch.

**Nodes covered by the guard** (every SDK node that inserts `RtEntity` instances through
`TenantRepository.ApplyChangesAsync`):

| Node | Where the guard runs |
|------|----------------------|
| `ApplyChanges@1`, `ApplyChanges@2` | on the entity updates of the batch, before the dry-run branch |
| `ImportFromExcel` | on the insert list, before the dry-run branch and the write |
| `CreateFileSystemItemUpdate@1` | on the single file-system-item insert, before the write session is opened |
| `CreateZipArchive@1` (`persistAsFileSystemItem`) | on the file-system-item insert, before the write session is opened |
| `RegisterSelfReportedMeteringPoint@1` | in the node's single write helper, so customer, metering point, anchor and participation period are checked; a refusal aborts the transaction |
| `SaveTimeRangeSeriesInArchive@1` | on the anchor entities it inserts, before the write session is opened (archive rows are stream data, not entities, and are not checked) |

Not covered, by decision: `NotificationDeliveryState` writes of the notification engine (`NotificationDeliveryStateStore`).
The type is an internal System type that no CK author can flag with `replacesGenericCreate`, and guarding it would cost a
CK-cache access on the hot per-notification path for no protection.

**Using the guard in a custom write node.** A node that inserts entities itself must call the guard once per batch
**before** it opens a write session or calls `ApplyChangesAsync`:

```csharp
public class MyWriteNode(NodeDelegate next, IMeshEtlContext etlContext, ICkCacheService ckCacheService) : IPipelineNode
{
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        List<IEntityUpdateInfo<RtEntity>> updates = BuildUpdates(dataContext);
        // runs the generic-create guard, then the attribute-access guard
        await RtAttributeAccessGuard.EnsureWritesAllowedAsync(etlContext, ckCacheService, updates); // throws, nothing written
        // ... session, ApplyChangesAsync, commit
    }
}
```

Take `ICkCacheService` as a constructor parameter (DI). Let the exception propagate: it fails the run. Do not swallow it
in a `try/catch` that logs a store error. Tests belong next to the node: refused without marker (assert that
`ApplyChangesAsync` was never called), allowed with `ConfigureRun(..., OwnRunMarker())`, non-flagged types and updates
unaffected (see `ReplacedCreateTestSupport` in the test project).

### Attribute access in pipelines: Hidden, MethodOnly, ReadOnly

A pipeline runs with system rights and reads the repository directly, so the GraphQL guards of CK v2 attribute access
(`access: Hidden | MethodOnly | ReadOnly`) do not reach it. `MeshAdapter.Sdk/Common/RtAttributeAccessGuard` applies them
(rules from the engine helpers: `CkTypeAttributeGraph.IsReadableOutsideMethod` / `IsWritableOutsideMethod`):

| Access | Emitted by extract nodes | Filter / sort / query column | Written by load nodes |
|--------|-------------------------|------------------------------|-----------------------|
| `ReadWrite` | yes | yes | yes |
| `ReadOnly` | yes | yes | **refused** (also on insert, also in a method run) |
| `MethodOnly` | yes | yes | **refused**, except in the method run of the entity's type |
| `Hidden` | **dropped** (also record members) | **refused** | **refused** (also in a method run) |

* **Read.** `DropHidden` / `DropHiddenAsync` return the entity without Hidden values: the same instance when nothing is
  hidden, otherwise a copy (the engine's entity may be shared/cached, `RemoveAttribute` is internal). Used by
  `GetRtEntitiesByType@1` (type and interface variant), `GetRtEntitiesById@1`, `GetRtEntitiesByWellKnownName@1`
  (attributes copied back into the items), `GetAssociationTargets@1`, `CheckDuplicate@1` (existing entity),
  `BackfillFromRtEntity@1` and, on the change-stream documents, `FromWatchRtEntity@1` (`Document`, `DocumentBeforeChange`).
  Not changed: `GetPipelineConfigByCkTypeId` / `GetPipelineConfigByWellKnownName` (controller-projected configuration,
  not tenant entities), `RevealSecret@1` (deliberate Secret reveal), stream-data nodes (archives refuse Hidden columns in
  the engine, `ArchiveHiddenColumnGuard`), nodes that read fixed platform types (data point mappings, notification,
  community energy, file system).
* **Filter / sort.** `EnsureNotHidden(cache, tenant, node, types, paths, usage)` throws `RtAttributeHiddenException`
  (`RT_ATTRIBUTE_HIDDEN`; node path and configured path, never a value) before any query: `GetRtEntitiesByType@1`,
  `GetRtEntitiesById@1`, `GetAssociationTargets@1`, `GetOrCreateRtEntitiesByType@1`, `CheckDuplicate@1`,
  `FromWatchRtEntity@1` (in `StartAsync`), `GetQueryById@1` (the node's filters). An entity-selector key
  (`nav.Type[passwordHash=X]->name`, an equality lookup) is refused when it names a Hidden attribute of any CK type of the
  tenant; the error shows the path with the selector values removed (`WithoutSelectorValues`: everything from the first `=` inside a selector to the last `]` is replaced, but that `]` only ends the redaction when the rest is a valid path suffix — `->name`, `.name`, `::meta` or nothing; an unclosed selector, a value with a `]` followed by anything else, or a quoted value still open at that `]` (odd number of `'` or `"` between the `=` and the `]`, or a quote still open when the quotes are read in order) is redacted to the end of the path; the same rule as the asset repository's access errors). It reuses the engine's `ArchiveHiddenColumnGuard` (segments case-insensitive, `[*]` ignored, a record column
  that contains a Hidden member counts). Interface queries check every implementing type; a navigated path
  (`role.Type->attribute`) is judged by its trailing attribute on every CK type of the tenant (conservative).
* **Stored queries.** `EnsureStoredQueryNotHidden(cache, tenant, node, query)` checks the paths a persisted query carries
  itself - columns, field filters, sort orders, attribute-search paths, group-by and aggregation columns, for every runtime and
  stream-data query kind - against the query type and every type derived from it (an unknown query type, e.g. a CK interface,
  against every type of the tenant). A stored filter on a Hidden attribute is an oracle for its value (the number of rows answers
  the guess); the asset repository refuses to save such a query, but a query can also arrive through an import, a
  restore or an older version. Called by `GetQueryById@1` (before the query, for runtime and stream-data queries) and
  `PrepareNotification@1` (before the subscription's query runs; the refusal is recorded as the preference's `LastError`).
  Usages in the error: `stored query column`, `stored field filter`, `stored sort order`, `stored attribute search`,
  `stored group-by column`, `stored aggregation column`.
* **Write.** `EnsureWritesAllowedAsync` (all nodes that called `GenericCreateGuard` now call it; it runs that guard
  first) refuses the whole batch with `RtAttributeWriteRestrictedException` (`RT_ATTRIBUTE_WRITE_RESTRICTED`,
  `Refusals` = type, attribute path, access, cause). Checked per update (not Delete): attributes and record members in
  `RtEntity.Attributes`, `RecordArrayItemUpdates` (attribute and members) and `ClearSecretAttributes`. A `MethodOnly`
  write passes only if `MethodInvocation` is present, its `MethodId` is one of `AllMethods` of the entity's type (own or
  inherited, ordinal) and its `PipelineRtId` is the running pipeline (pattern of `GenericCreateGuard`); causes
  `METHOD_ONLY_MISSING_METHOD_INVOCATION`, `METHOD_ONLY_METHOD_MISMATCH`, `METHOD_ONLY_PIPELINE_MISMATCH`. A `Replace` of
  an entity whose type has an attribute this run may not write is refused (`REPLACE_WOULD_CLEAR`): the replacement
  document would clear the stored value. Presence counts as a write, so read-modify-write of a whole entity fails on a
  ReadOnly/MethodOnly attribute. Runs before the dry-run branch, so a dry run reports the refusal.
* **Identity-owned User fields and identity associations.** The same call enforces the engine's list
  `IdentityOwnedWrites` (`ConstructionKit.Contracts`), which asset-repo GraphQL and the user-started RT import enforce too:
  the `System.Identity/User` attributes `NormalizedUserName`, `NormalizedEmail`, `EmailConfirmed`, `PhoneNumberConfirmed`,
  `TwoFactorEnabled`, `LockoutEnabled`, `ResetPasswordOnLogin`, `Claims`, `UserLogins`, `PreferredChannelBindingId`,
  `LockoutEnd`, `AccessFailedCount`, and the edges of the association roles `System.Identity/AssignedRole`, `GroupMember`,
  `ChildGroup`, `MayActAs`, `GrantsPermission`. Only the identity service writes them (its REST API and methods: role-change
  guard, audit, 2FA, external logins). Matching is version-less and case-insensitive on the attribute name.
  - An attribute of the list is refused like a `MethodOnly` attribute (cause `IDENTITY_OWNED`): on insert, update, record-array
    item update and as a value of a `Replace`; a `Replace` of a User that leaves one out is refused with `REPLACE_WOULD_CLEAR`.
    It is allowed in the method run of the User type (the `MethodOnly` rule). An attribute that its CK access already refuses
    (`LockoutEnd`, `AccessFailedCount` are `ReadOnly`) is reported once, with the access cause.
  - An association change of a listed role is refused in both directions, on insert **and** delete (cause `IDENTITY_OWNED`,
    access `Association`, path `association <roleId> -> <target type>`; rtIds are not in the message). It is allowed only in
    the method run of a `System.Identity` type at either end of the edge (marker present, method of that type, declared by a
    `System.Identity` type, running pipeline). A method of a tenant model's type does not open them.
  - Write nodes pass their association changes through the overload
    `EnsureWritesAllowedAsync(etlContext, cache, entityUpdates, associationUpdates)`: `ApplyChanges@2`,
    `SaveTimeRangeSeriesInArchive@1`, `ImportFromExcel@1`, `CreateFileSystemUpdate@1`, `CreateZipArchive@1`,
    `RegisterSelfReportedMeteringPoint@1`. `ApplyChanges@1` writes no associations. `NotificationDeliveryStateStore` stays
    exempt (fixed internal System type and role).
  - Not affected: the identity service's own repository writes, blueprint seeds and tenant restores (they never run in a
    pipeline). Tests: `Nodes/Access/IdentityOwnedWriteGuardTests` (unit, synthetic System.Identity graph) and the
    identity-owned section of `IdentityCredentialGuardPipelineTests` (integration, real model).
* **Cache.** Types unknown to the tenant CK cache are not judged. An unloaded cache is loaded first;
  if that fails the guard fails closed (`RtAttributeAccessCheckUnavailableException`, retryable).
* **Tests.** Test model `Helpers/AttributeAccessTestModel` (every access, a record with a Hidden member, a method);
  guard rules in `Nodes/Access/RtAttributeAccessGuardTests`, node wiring in `NodeAttributeAccessTests` /
  `NodeAttributeAccessMoreTests`, stored queries in `StoredQueryAccessTests` (unit) and
  `IntegrationTests/Nodes/Access/StoredQueryHiddenAttributeIntegrationTests` (real MongoDB, `GetQueryById@1` and the notification
  engine; test attribute `MeshAdapterIntegrationTest/SensorReading.ReadingSecret`, `access: Hidden`). `SessionNodeTestBase.CkCache` is a loaded cache that knows no type (pass-through).
  A new node that emits entities must call `DropHidden`, a new node with a configurable filter must call
  `EnsureNotHidden`, a new node that runs a stored query must call `EnsureStoredQueryNotHidden`, a new write node must call `EnsureWritesAllowedAsync`.
* **Credential guard regression tests.** `tests/MeshAdapter.Sdk.IntegrationTests/Nodes/Access/IdentityCredentialGuardPipelineTests`
  prove the rules for the real `System.Identity` user (snapshot of the compiled model in `TestData/ck-models/`, see the README there):
  no extract node emits `PasswordHash`, `SecurityStamp` or `UserTokens`, filters and sorts on them are refused (also in the
  persisted query's own filters of `GetQueryById@1`), and `ApplyChanges@1/@2` refuse writes of the Hidden, MethodOnly
  (`UserName`, `Email`) and ReadOnly (`LockoutEnd`, `AccessFailedCount`) attributes; the seeded user carries fixed dummy values that
  no output, error or log line may contain. They also prove that every identity-owned User attribute (update,
  `ApplyChanges@1/@2`) and every identity association role (insert and delete, from either end) is refused outside an
  identity method run and allowed in it. Since the engine change the generic writers refuse every new `System.Identity/User`
  with `GENERIC_CREATE_REPLACED_BY_METHOD` (users are created by `User.CreateUser-1`), so the insert tests assert that refusal
  (also for an insert without any restricted attribute); the attribute refusals (`RT_ATTRIBUTE_WRITE_RESTRICTED`,
  `IDENTITY_OWNED`) are proven by the updates of the seeded user.

---

## Configuration

### MeshAdapterConfiguration

**Configuration Section**: `"Adapter"`

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `ReportingServiceUrl` | string | `https://localhost:5007` | Report service endpoint |
| `AuthorityUrl` | string | `https://localhost:5003` | Identity service issuing the access tokens accepted by secured trigger nodes |
| `AuditAnonymousInvocations` | bool | `false` | Stores an event per invocation of an anonymous trigger route. Opt in per environment; the decision always reaches the adapter log at debug level regardless |
| `ServiceTokenEnforcement` | enum | `Enforce` | `Enforce` refuses a client-credentials token of another tenant, or one without `tenant_id`, with `403` on secured trigger routes; `Warn` lets it pass and records a warning event instead (env `OCTO_ADAPTER__SERVICETOKENENFORCEMENT`) |
| `StreamDataHost` | string | `127.0.0.1` | CrateDB hostname |
| `StreamDataUser` | string | `crate` | CrateDB user |
| `StreamDataPassword` | string | (empty) | CrateDB password |
| `StreamDataCoverageCacheTtlSeconds` | int | `60` | TTL of the measured archive-coverage memo used by `GetQueryById@1`'s resolution-aware archive selection; the adapter's equivalent of the platform services' `StreamData:Coverage:CacheTtlSeconds` (env `OCTO_ADAPTER__STREAMDATACOVERAGECACHETTLSECONDS`) |

### RuntimeReadGuardOptions

**Configuration Section**: `"RuntimeReadGuard"` (engine-mongodb, registered by the adapter with `AddRuntimeReadGuard`; helm
`runtimeReadGuard.mode` / `runtimeReadGuard.maxTake` / `runtimeReadGuard.defaultTake` / `runtimeReadGuard.maxResultTake`)

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Mode` | text | `Warn` | `Off`, `Warn` or `Enforce` (`Enforce`: a judged node read without `take` is complete up to `DefaultTake` and fails above it with `RUNTIME_READ_LIMIT_EXCEEDED`; without `DefaultTake`, or with a `take` above `MaxResultTake` - else above `MaxTake` - it is refused with `RUNTIME_READ_UNBOUNDED`; every other read is reported as in `Warn`). `Warn`: a node that reads runtime entities without `take` or with a `take` above `MaxTake` logs one warning (event 41001, "Unbounded runtime-entity read") per execution and node and counts `octo.engine.runtime_read.unbounded` (labels `tenant`, `ck_type`, `node_type`, `mode`). `Off` logs and counts nothing. Any other value is logged once (event 41002) and treated as `Warn`. No mode ever cuts a result (env `OCTO_RUNTIMEREADGUARD__MODE`) |
| `MaxTake` | int | `1000` | Largest `take` that counts as bounded; `int.MaxValue` is unbounded (env `OCTO_RUNTIMEREADGUARD__MAXTAKE`); helm fails the render for a `runtimeReadGuard.maxTake` that is not a whole number from 1 to 2147483647 (Also a fractional value, one above Int32 or a text with a leading zero) |
| `DefaultTake` | int | unset | Most entities a judged node read without `take` may match. `Enforce`: complete up to it, the node fails above it. `Warn`: the planned limit, results are unchanged and only judged against it (AB#11348). Env `OCTO_RUNTIMEREADGUARD__DEFAULTTAKE`, rendered only when set. Never above the effective maximum (`MaxResultTake`, else `MaxTake`); a larger value is logged at startup (warning 41002), except in `Warn` without `MaxResultTake`: there the reads are judged at `MaxTake` without that warning, so set both |
| `MaxResultTake` | int | unset | Largest `take` of a judged node read; a higher one is refused in `Enforce` and only reported in `Warn`. Under `targetTenants` the limits apply per tenant. Also the entity bound of aggregation queries (unset: 10000, AB#11308). Not `MaxTake`, which stays the guard's bound and the page size (env `OCTO_RUNTIMEREADGUARD__MAXRESULTTAKE`, rendered only when set) |
| `MaxGroups` | int | `1000` | Most groups a grouping query of `GetQueryById@1` may yield; `Enforce`: above it the node fails with `RUNTIME_READ_LIMIT_EXCEEDED`, `Warn`: unchanged and reported (41006). Below 1 = default (env `OCTO_RUNTIMEREADGUARD__MAXGROUPS`; the chart does not render it) |

**Cluster mode and lower bound.** The communication operator projects the cluster's mode
(`operator.runtimeReadGuardMode`) as `runtimeReadGuard.mode` and the caps as `runtimeReadGuard.defaultTake` /
`runtimeReadGuard.maxResultTake` (lowest layer, a ValueOverride may change them), and passes the mode again as the lower
bound `runtimeReadGuard.minimumMode` with `--set`, which no values file overrides. The chart renders the higher of
`runtimeReadGuard.mode` and the bound (`Off` < `Warn` < `Enforce`): a per-adapter ValueOverride may raise the mode,
never lower it. Both values accept `Off`, `Warn` or `Enforce` in any letter case and render the canonical spelling;
an unquoted `Off` in a values file (YAML boolean `false`) renders `Off`; any other value fails the render (the engine
would run it as `Warn` and undercut an `Enforce` bound). Unset bound: no bound, the chart renders the mode as before.

**Configuration errors.** The adapter validates the section when it starts (hosted service
`RuntimeReadGuardStartupValidation`: warning or error 41002 before the first read). The chart refuses every `runtimeReadGuard` number that is not a whole number from
1 to 2147483647 (a fractional `250.5`, a value above Int32, text) when it renders. Should such a value still reach the
adapter (a hand-written environment variable, a hot reload), the section cannot be bound: in `Enforce` the node reads
fail closed (no `DefaultTake`, no `MaxResultTake`, limit the raw `MaxTake` up to 1000, else 1000; error 41002) and the
adapter keeps running; in `Off`/`Warn` the guard runs as `Warn` and the reads stay unchanged - paging uses the default
page size 1000 instead of failing every node read (before, an unbindable section failed every paged node read,
also in `Warn`). A host that configures `Enforce` without registering the read cap (`AddRuntimeReadGuard`) refuses node
reads without take or above the page size (`RUNTIME_READ_UNBOUNDED`, error event 41102
`MeshAdapter.RuntimeReadCapPolicyMissing`, once); `GetAssociationTargets@1` has no `take` and is read complete without a
limit there. Configured caps in `Warn` without the policy log 41102 once as a
warning. Details: `octo-construction-kit-engine-mongodb/docs/runtime-read-guard.md`.

**Limits of node reads (AB#8911, AB#11347).** A node read is complete or it fails; it is never cut. A `take` set by the
author returns at most that many entities, as asked. Judged node reads: `GetRtEntitiesByType@1` (by type, per tenant
under `targetTenants`), `GetQueryById@1` (simple runtime queries) and `GetAssociationTargets@1` (per origin, both
directions of `Any` together). In `Enforce`:

- without `take`: complete up to `DefaultTake`. As soon as more entities match, the node fails with
  **`RUNTIME_READ_LIMIT_EXCEEDED`** (`RuntimeReadLimitExceededException`: node type and path, pipeline, tenant, CK type,
  limit, hits, for association targets the origin). Nothing is written to the target path. The total of the first page
  decides, so the check costs no extra query; for association targets at most one target more per origin is read.
- without `take` and without `DefaultTake`, or with a `take` above `MaxResultTake` (else `MaxTake`): refused with
  `RUNTIME_READ_UNBOUNDED` (`RuntimeReadUnboundedException`) before anything is read. `GetAssociationTargets@1` has no
  `take` option and is never refused: without `DefaultTake` its limit is `MaxResultTake` (else `MaxTake`).
- aggregation queries of `GetQueryById@1` above `MaxResultTake` entities (unset: 10000) or `MaxGroups` groups fail with
  `RUNTIME_READ_LIMIT_EXCEEDED`; in `Warn` they run unchanged and log 41006 and, as an unbounded read, 41001. Within
  the bounds they log neither, in both modes.

What to do: narrow the filter, or set a `take` of at most the limit and read in pages with `skip` (at most 1000 per read is
the recommended page size).

In `Warn` the limits are the planned ones and change no result. Each read is reported when its hits are known: 41007
(would fail), 41005 (would be refused), 41008 (limits are not configured), 41009 (within the limits, once per pipeline
node and hour: the proof that the node ran; at most 5000 lines of 41008 and 41009 per process and hour, 41010 says when
that is reached), and the counter `octo.engine.runtime_read.node_reads` with the label
`case`. **Set the limits on a cluster in `Warn` only when every mesh and EDA adapter there has AB#11347: older versions
cut results as soon as a limit is set, also in `Warn`.** Adapters with and without it can run side by side.

How to read the signals before a switch to `Enforce`:

- A missing 41009 does not prove that a pipeline did not run. Aggregation queries of `GetQueryById@1` within their bound and
  the reads that are not judged (below) never log it: check the pipeline execution for them.
- The counter counts a node once per execution and case, not once per read in a loop.
- In a loop `Hits` of 41007 is the first overrun of the execution, not the largest. Do not size `DefaultTake` from it.
- Two nodes of the same type in one sequence share `NodePath`; a 41009 of one is no proof for the other.

Not judged, always complete: `GetRtEntitiesByWellKnownName@1` (its read is bounded by the names it resolves, and an
incomplete result would turn existing names into insert operations, `RtReadPaging.ReadAsync(applyCap: false)`), interface
reads (`ckInterfaceId`, take required) and the internal reads of other nodes. Internal reads that need every entity of a
CK type or every target of an association (AB#11213: `AllocateCommunityEnergy@1`, `CommunityEnergyBalance@1`,
`PrepareMeterReadings@1`, `GenerateDataPointMappings@1`, `ExportDataPointMappings@1`, `BuildMappingTargets@1`, the
well-known-name lookup of `ImportFromExcel@1`, the anchor lookup of `SaveTimeRangeSeriesInArchive@1` and
`RegisterSelfReportedMeteringPoint@1`) read in pages of at most `MaxTake` through `RtReadPaging`: the guard logs no 41001
for them, and a read of more than one page logs 41101 (`MeshAdapter.PagedRuntimeRead`: node, pipeline, tenant, CK type,
total, pages; information).

Rollout per environment, each step a values change with the usual go: adapters with AB#11347, the planned
`defaultTake` / `maxResultTake` in `Warn`, the gate of `octo-construction-kit-engine-mongodb/docs/runtime-read-guard.md`
("Gate for the switch to Enforce"), then `Enforce`.

Detection sits in the engine's runtime reads, so every node is covered, including future ones; reads outside a pipeline
are reported with node type `unknown`, at most once per tenant, CK type and hour. Details:
`octo-construction-kit-engine-mongodb/docs/runtime-read-guard.md`; operator page: Technology Guide, Query Limits.

### DefaultWriters (data permissions)

**Configuration Section**: `"DataPermissions:DefaultWriters"` (octo-construction-kit-engine, read by `AddRuntimeEngine`;
helm `dataPermissions.defaultWriteMode`, lower bound `dataPermissions.minimumWriteMode`), AB#10093; `TypeRolesMode`:
helm `dataPermissions.typeRolesMode`, lower bound `dataPermissions.minimumTypeRolesMode`, AB#10577

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `Mode` | text | `AuditOnly` | Default writer rule: a caller without a role of the type's writer set may not write an entity of a type no enforced data policy governs. `Off`: not evaluated. `AuditOnly`: the write passes, a warning per type and operation of a write call names the client id (never the subject), principal kind, roles, type and path. `Enforce`: refused with message 178 `RtDefaultWriteDenied`. Env `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE` |
| `TypeRolesMode` | text | `AuditOnly` | Mode of the per-type writer sets (`RolesByType`; the deploy-deciding System.Communication types need `CommunicationManagement` or `TenantManagement`). `AuditOnly`: the write passes and is logged (writer set `type`). `Enforce`: refused with message 179. An undefined value is taken as `Enforce`. Env `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE` |

The chart renders the variable always. The communication operator passes the cluster's mode as
`dataPermissions.minimumWriteMode` (`--set`); the chart renders the higher of it and `dataPermissions.defaultWriteMode`,
and the operator refuses a rendered release below the bound. Rules, writer sets and the survey:
`octo-construction-kit-engine/docs/data-permissions.md`, "Default writer rule"; operator page: Technology Guide, Users and Roles, Default writer roles.

`TypeRolesMode` (AB#10577) is rendered only when `dataPermissions.typeRolesMode` or the operator's bound
`dataPermissions.minimumTypeRolesMode` is set; both empty render nothing (engine default `AuditOnly`). The chart renders
the higher of the two, with `AuditOnly` as the floor when no bound is set, so a per-adapter value can raise the mode but
never lower it. The chart cannot tell the operator's `--set` from a workload's own `minimumTypeRolesMode`; while the
cluster sets no mode (`operator.typeRolesMode` of the operator chart empty, no `--set`) the operator checks the rendered
release against the floor `AuditOnly`, so `Off` only comes from the cluster's own bound. The
operator refuses a rendered release below the bound, like for `Mode`.

### Build Configurations

| Configuration | Description |
|---------------|-------------|
| `Debug` | Standard debug build |
| `Release` | Optimized release build |
| `DebugL` | Local development (uses NuGet packages from `../nuget`) |

### Dependency Injection

All components are registered via `ServiceCollectionExtensions.cs`:
- All pipeline nodes (Extract, Transform, Load, Trigger)
- The HTTP trigger of the SDK (`AddHttpRequestTrigger()`: `FromHttpRequest@2`, `IHttpRouteService`), after this
  adapter's `IdentityTokenCallerCheck`, `TenantEventHttpRouteAudit`, `HttpTriggerDryRunEndpoints` and
  `RuntimeRepositoryHttpRouteErrorMapper`
- MeshContextCreatorService (singleton)
- WellKnownNameLoader (scoped)
- RuntimeEngine with MongoDB repository
- StreamData database client

---

## HTTP API Handling

### Dynamic Route Registration

- **Middleware**: `DynamicRouteMiddleware` (SDK, added by `UseHttpRequestTriggers()` in `ApplicationBuilderExtensions`)
- **Service**: `IHttpRouteService` (SDK, `HttpRouteService`)
- **Route Key**: `{TenantId}/{Path}` with uppercase HTTP method

### Request Processing Flow

1. Extract path and method from HTTP context
2. Lookup registered route in internal dictionary
3. Authorize the caller unless the route was registered as anonymous
4. Parse request body based on Content-Type
5. Build the input `JsonObject` with path, method, body, query, files, formData, contentType
6. Execute pipeline with input
7. Return the resulting `JsonNode` as JSON

### Route Authorization

Routes are registered with an `AllowAnonymous` flag and a list of `RequiredRoles`. Anonymous
routes are served as before; all others are authorized in three steps and every decision is
both logged and written to the tenant's event log (see **Route audit** below):

1. A bearer token validated against `AuthorityUrl` (signature, issuer, audience, lifetime) —
   `401 Unauthorized` when missing or invalid.
2. The token's tenant (`tenant_id`) must be the tenant this adapter serves — `403 Forbidden`
   otherwise. This runs before the role check, so a role of the same name in another tenant never
   opens a route. It applies to user tokens and also to client-credentials tokens
   (no `sub` / name-identifier claim), which identity stamps with `tenant_id`. A token
   without a tenant claim is rejected rather than waved through. `allowed_tenants` is deliberately
   ignored, it drives tenant selection rather than authorization (same rule as
   `TenantAuthorizationMiddleware` in octo-common-services). There is no cross-tenant allow-list.
   For client-credentials tokens the check can be relaxed per environment with
   `ServiceTokenEnforcement=Warn` (`OCTO_ADAPTER__SERVICETOKENENFORCEMENT=Warn`): the request then
   passes, but is logged and recorded as a warning event ("would be denied") naming the client id
   and the token tenant. User tokens are always enforced. In Kubernetes the chart value
   `serviceTokenEnforcement` sets the variable; per tenant it is overridden on the adapter entity
   with a `ValueOverride` (Path `serviceTokenEnforcement`, Value `Warn`) or a `ValuesYaml` line,
   followed by a redeploy of the adapter. Adapters built on this SDK with their own chart (EDA)
   need the same value in their chart.
3. When roles are configured the caller must hold at least one — `403 Forbidden` otherwise.
   Without roles a valid token of the right tenant is enough.

| Node | Anonymous | Sees credential headers | Reason |
|------|-----------|-------------------------|--------|
| `FromHttpRequest@1` | yes | no | Deprecated, kept unchanged for existing pipelines |
| `FromHttpRequest@2` | configurable, default no | no | `AllowAnonymous` on the node |
| `FromTeamsBot@1` | yes | yes | Validates its own Bot Framework token, so it needs the raw header |

### Route audit

Each decision on a secured route is written to the tenant's event log as a
`System.Notification/Event` tagged with the `MeshAdapter` source, so an operator sees it in Studio
under **Repository → Events** filtered by *Adapter*. Denials are warnings, an authorized call is an
information entry, and every message names the decision, the route, the caller's subject and — where
known — the tenant and roles. The credential itself is never part of a message.

`IAdapterEventService` (`src/MeshAdapter.Sdk/Services/AdapterEventService.cs`) opens a scope per
event to reach the scoped `IEventRepository`, mirroring the communication controller's own event
service, and swallows any failure into a warning: an unavailable event log must never turn a trigger
invocation into a `500`. Only the repository is taken from the notification package —
`AddOctoNotification()` would additionally install a blueprint bootstrap, notification and markdown
services and replace the runtime engine's audit sink.

Anonymous routes are audited on two different granularities, because the two facts have very
different value and cost. The **existence** of an unauthenticated route is a standing exposure, so
it is recorded once per deployment as an information event (`Route POST /x registered without
authentication`) — unconditionally, since that is what an operator needs to find open doors.
Individual **invocations** carry no caller identity and serve public webhooks, so they are traced
at debug level and stored as an event only when `AuditAnonymousInvocations` is set. Both of those
sinks are quiet by default and each has its own switch: the log line is emitted unconditionally but
suppressed by the adapter's default minimum level, so it becomes visible once
`OCTO_ADAPTER__MINIMUMLOGLEVEL` is lowered to `Debug`, while the event needs the setting above.
What remains visible with neither switch touched is the registration event and the pipeline
execution row, the latter being the only per-invocation record that has retention.

The setting is off by default in every build and environment, and is opted into per environment —
`OCTO_ADAPTER__AUDITANONYMOUSINVOCATIONS=true` for a container, or
`--Adapter:AuditAnonymousInvocations=true` for an adapter started from a build directory, which is
how `Start-Octo` in octo-tools already passes `--Adapter:TenantId`. A build-conditional default was
deliberately rejected: it cannot be asserted from a test run (tests compile as `Debug`, so the
`Release` branch is unreachable) and it would have missed both development setups anyway, since
octo-tools defaults to running `Release` output and getting-started runs released images.

The cost this guards against was measured on a real half-year-old tenant: the event log ran at 39
entries/day totalling 704 KB on disk, and nothing prunes it — so a webhook taking one request per
minute would add roughly 37× the whole existing log every day.

The `Authorization`, `Proxy-Authorization` and `Cookie` headers are withheld from `input["headers"]`
on every route, unless the trigger node opted in via `ReceivesCredentialHeaders`. The data root is
echoed back in the response, can be persisted by nodes such as `SetPipelineExecutionResult@1`
(default `Path: $`) and is rendered in the Studio debug panel when debugging is enabled - so
forwarding the credential would put a replayable token in all three places.

Whether the adapter authorized the caller (`AllowAnonymous`) and whether the pipeline needs to see
the credential (`ReceivesCredentialHeaders`) are **separate questions**, and conflating them was a
defect: platform apps attach the operator's token per host rather than per route, so an anonymous
route routinely receives a token it never asked for. `FromTeamsBot@1` is the only trigger that opts
in, because Bot Framework issues its own tokens which the platform gate cannot validate, leaving the
node to check the header itself.

### Response Formats

| Type | Format |
|------|--------|
| Success | JSON object/array from pipeline |
| Error | `OperationFailedErrorDto` with failure details |

---

## Additional Features

### Error Handling

- **MeshAdapterPipelineExecutionException**: Custom exception with context information
- **Write-Conflict Retry**: ApplyChangesNode retries 5 times on MongoDB conflicts
- **Semaphore Concurrency**: Email sender limits concurrent emails
- **Operation Validation**: Automatic error checking on database operations

### Data Enrichment

- MongoDB to MongoDB (BackfillFromRtEntityNode)
- External API integration (MakeHttpRequestNode)
- AI-powered content analysis (AnthropicAiQueryNode)

### File Handling

- Excel import with hierarchy support
- PDF OCR extraction (IronOCR)
- Multipart file upload via HTTP
- Base64 encoding for binary transfer

### Real-Time Features

- Change stream monitoring (RxJS Observables)
- WebSocket support via SignalR
- Event-driven pipeline triggers
- Asynchronous command bus (event hub: Wolverine for events, RabbitMQ.Client for commands)

---

## Pipeline Schema Generation

The build process auto-generates a `pipeline-schema.json` file that provides a JSON Schema describing all available pipeline node configurations. This schema can be used for editor autocompletion and validation when authoring pipeline definitions.

### How It Works

- The `GeneratePipelineSchema` MSBuild target runs automatically after Build
- It executes `dotnet exec "$(TargetPath)" --generate-pipeline-schema <output-path>` to invoke the adapter's built-in schema generator
- The `NodeSchemaRegistry` discovers all registered pipeline nodes and produces a complete JSON Schema
- The schema is only regenerated when the binary changes (incremental build)

### Output

- **File**: `pipeline-schema.json` in the build output directory
- **Format**: Standard JSON Schema
- **Enum values**: All enums use CONSTANT_CASE format (e.g. `NOT_EQUALS`, `DATE_TIME`)

### Opting Out

To disable automatic schema generation, set the MSBuild property:

```xml
<PropertyGroup>
  <GeneratePipelineSchema>false</GeneratePipelineSchema>
</PropertyGroup>
```

---

## Key Technologies & Dependencies

| Technology | Purpose |
|------------|---------|
| .NET 11.0 | Runtime framework |
| MongoDB | Primary data store |
| CrateDB | Time-series database |
| IronOCR | PDF text extraction |
| Anthropic Claude | AI query processing |
| DistributionEventHub (Wolverine, RabbitMQ.Client) | Asynchronous messaging |
| Newtonsoft.Json | JSON parsing |
| Markdig | Markdown to HTML conversion |
| SignalR | Real-time communication |
