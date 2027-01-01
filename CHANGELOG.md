# Changelog

Notable changes of the OctoMesh mesh adapter. Newest first; entries name their work item.

## [Unreleased]

### Security (a run reports only its own result)

- AB#10113: a run could report the result (`OutputData`) of another run. A run now only reports a result that it wrote
  itself, also a leased run. A result that the run set before `Fail@1` is still reported. Results that are already stored
  are not corrected. Needs the octo-communication-sdk version with `IEtlContext.PipelineExecutionResult`. No change of the
  CK model or the controller contract.
  **Adapters that use `Sdk.MeshAdapter` need both new packages** and have to be rebuilt. An own implementation of
  `IMeshEtlContext` needs the new property.
  **Limitation (AB#11914):** `SetPipelineExecutionResult@1` is not supported inside `BufferData@1`.

### Added (runs that do not overlap)

- AB#11359: the setting `concurrency` (`group`, `whenBusy`, `maxWait`) of octo-communication-sdk works on the triggers of the
  mesh adapter: every run starts through its run guard. `FromHttpRequest@1` answers a refused start with 409
  (`errorMessage`, `errorCode`, `activeExecutionId`), as `FromHttpRequest@2` does. The cron trigger
  `FromPipelineTriggerEvent@1` also takes `whenBusy: Coalesce`: all ticks during an active run become one run after it. A
  waiting tick keeps its place when the pipeline is deployed again. `FromEmail@1`, `FromMicrosoftGraphEmail@1`,
  `FromMicrosoftGraph@1`, `FromSignal@1`, `FromTeamsBot@1` and `FromSendNotification@1` do not support it yet, the
  deployment is refused. Without the setting nothing changes. An
  older mesh adapter ignores the setting: update the adapter before the blueprint that uses it.

### Changed (read guard)

- AB#11587: `RtReadPaging` declares to the engine that it handles limited reads (`RuntimeReadCapPolicy.Apply` with
  `handlesLimited`). Results, errors and log events are unchanged. Needs the engine version with this overload.
- AB#11586: an aggregation query of `GetQueryById@1` within its entity and group bound no longer logs event 41001 and is
  no longer counted in `octo.engine.runtime_read.unbounded` (engine fix). Above a bound nothing changes: 41006 is logged, in `Warn`
  41001 as well.

### Changed (AB#11755)
- The chart's `OTEL_DOTNET_AUTO_TRACES_ADDITIONAL_SOURCES` lists the `ActivitySource` `Meshmakers.Octo.DistributionEventHub`, so the trace of a call over the bus is exported. No value to set.

### Fixed (the end of a run whose pipeline is deployed again)

- AB#11885: a run whose pipeline is deployed again or removed while it works ends properly: the HTTP caller gets the answer
  of the run instead of an empty 200, and the execution its real end state instead of `Running` for ever. The run keeps the
  registration it was started with until its end.

### Fixed (ApplyChanges@2 never drops a delete silently)

- AB#11625: **Behaviour change.** When a batch of `ApplyChanges@2` deletes an entity and then updates or replaces the
  same entity (record array item updates and Secret clears included), the node fails with the new code
  `APPLY_CHANGES_DELETE_THEN_UPDATE`, names CK type id and RtId, and writes nothing of the batch, also in a dry run
  and also when the two changes name different CK types of one collection (base and derived type).
  Before, the changes were merged into one update, the delete was lost and the pipeline stayed green; a billing document
  that was to be deleted could be released and numbered. **What a custom pipeline has to do:** send only the delete
  or only the other change; a deleted entity cannot be changed by a later batch either. Update then delete: the delete
  wins as before, now also when the two name different CK types of one collection (before, the engine refused that
  batch). Unchanged: delete then insert, the sync with `targetTenants`, and `ApplyChanges@1` (the last change wins).
  This changes a released node version in place: a one-off exception for this defect (decision of Markus Roider,
  2026-12-22) to the rule that a released node version keeps its behaviour, which stays as it is.

### Changed (HTTP trigger from the SDK)

- AB#11573: `FromHttpRequest@2`, its route service, response guard and middleware, its configuration and the
  `HttpMethod` enum come from octo-communication-sdk (`Sdk.Common.Web`, `Sdk.Pipeline`); same node name, version and
  properties. The mesh adapter plugs in its caller check (`IdentityTokenCallerCheck`), its tenant event audit
  (`TenantEventHttpRouteAudit`), its dry run and its `RuntimeRepositoryException` answer
  (`RuntimeRepositoryHttpRouteErrorMapper`) before `AddHttpRequestTrigger()`. Behaviour is unchanged except that the
  route table is now thread-safe and a replaced pipeline cannot remove the route of its successor. No site token and
  no CORS origin is configured, so neither applies to the mesh adapter. `FromHttpRequestNodeConfiguration2` and
  `HttpMethod` moved out of the `Meshmakers.Octo.MeshAdapter.Nodes` package into `Meshmakers.Octo.Sdk.Pipeline`
  (`Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers`).
- Renamed log categories (for log filters and queries): `Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests.HttpRequestService`
  is now `Meshmakers.Octo.Sdk.Common.Web.HttpTriggers.HttpRouteService`,
  `Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger.FromHttpRequestNode2` is now
  `Meshmakers.Octo.Sdk.Common.Web.HttpTriggers.FromHttpRequestNode2`, and the caller check logs as
  `Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests.IdentityTokenCallerCheck`. No Dash0 rule, dashboard or
  log-level setting used the old names. The exception of a refused or duplicate route is now the SDK's
  `HttpRouteException` instead of `Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests.HttpRequestException`.

### Fixed (a node read is complete or fails, never cut)

- AB#11347 (Feature AB#10603; breaking in `Enforce`): `GetRtEntitiesByType@1`, `GetQueryById@1` (simple queries) and
  `GetAssociationTargets@1` (per origin, new) without `take` return the complete result up to
  `RuntimeReadGuard:DefaultTake`; when more entities match, the node fails with the new code
  `RUNTIME_READ_LIMIT_EXCEEDED` and writes nothing. Before, the result was cut to the limit and the pipeline stayed green.
  A `take` set by the author works as before; `RUNTIME_READ_UNBOUNDED` stays for reads refused before anything is read.
  The nodes that must stay complete (AB#11213, AB#11215, AB#11254, `GetRtEntitiesByWellKnownName@1`) are never limited.
- AB#11348: in `Warn` `defaultTake` / `maxResultTake` are the planned limits and change no result. The log names the reads
  that would fail (41007) or be refused (41005) with pipeline, node and hits, says when no limits are configured (41008),
  and proves that a node ran within them (41009); 41008 and 41009 are bounded per process and hour (41010). 41101 names the pipeline too. Set the limits on a cluster in `Warn` only
  when all its mesh and EDA adapters have this version: older ones cut.
- AB#11308: an aggregation query of `GetQueryById@1` above its bound (`maxResultTake`, unset 10000 entities; 1000 groups)
  fails in `Enforce` with `RUNTIME_READ_LIMIT_EXCEEDED`; in `Warn` it is unchanged and reported (41006).
- Needs `octo-construction-kit-engine-mongodb` with AB#11347.

### Fixed (security: McpToolCall@1, LlmQuery@1 and AnthropicAiQuery@1 send tokens only to allowed MCP servers)

- AB#11165 (security): **Behaviour change, rollout precondition.** `McpToolCall@1` sends its service-account token only
  to an MCP server on the adapter's new **MCP server allow-list**: `Adapter:McpServerAllowList`, env
  `OCTO_ADAPTER__MCPSERVERALLOWLIST`, chart value `mcpServerAllowList`, set **only by the cluster**: the
  communication operator passes `operator.mcpServerAllowList` (octo-helm-core) to every mesh adapter as
  `--set mcpServerAllowList`, also when it is empty, so no ValueOverride or ValuesYaml of an adapter entity can set
  it. The chart always renders the variable (empty included, a value that is not a string renders empty), and the
  SDK (`AddOctoMeshAdapter`, so every adapter that hosts these nodes) reads the list only from
  `OCTO_ADAPTER__MCPSERVERALLOWLIST`: a value from an appsettings file a workload mounts, or from any other
  configuration source, is dropped. An adapter that gets no such variable, such as the EDA adapter, sends no MCP
  token. Base URLs separated by comma, semicolon or white space, e.g. the installation's MCP service
  `https://mcp.<domain>`. The list is **empty by default, and empty means no token is sent to any URL**: until a cluster
  sets it, every `McpToolCall@1` node fails closed, including the shipped System.Ai.Knowledge pipelines (lint,
  platform-updates, write-page, apply-proposal), and `LlmQuery@1` / `AnthropicAiQuery@1` with an MCP identity run
  without their MCP tools (System.Ai.Knowledge generate-agentic, MeshmakersAccounting ai-prompt and document-ingest).
  Neither helm-core nor the operator sets a default. **Release order:** this adapter (image and chart) first, then
  octo-helm-core and the communication operator. The new operator refuses every mesh adapter release whose rendered
  `OCTO_ADAPTER__MCPSERVERALLOWLIST` is missing or is not the cluster's value, so a workload pinned to an older
  adapter chart is refused on its next deploy until it moves to this chart. Under an older operator this adapter
  reads a list that the adapter entity's ValueOverride or ValuesYaml can set; that is still narrower than before
  (no list at all), and the first reconciliation by the new operator replaces it with the cluster's list. Before, the nodes accepted any http(s) URL from the pipeline
  definition, its AiConfiguration or an McpConfiguration and sent the service-account (or delegated caller) token
  there, so a pipeline editor (or a restored archive) could send it to a host of their choice.
  - The URL comes only from the `McpServerUrl` of the `System.Communication/AiConfiguration` named by
    `aiConfigurationName` (now required); the node-level `mcpServerUrl` fallback is gone and a node that sets it is
    refused with an error naming `aiConfigurationName`. https only, plain http only on a loopback address, no user
    info, query or fragment. An allow-list entry matches scheme, host, port and a path prefix of whole segments;
    entries that break the URL rule are ignored with a warning. Tenant data cannot extend the list.
  - `mcpServiceAccountConfigName` must be a `System.Communication/ServiceAccountConfiguration` the pipeline links with
    `Uses`; any other name is refused before a token is requested.
  - A refusal names the host and the setting, never the token, and is a configuration error outside `continueOnError`.
  - `LlmQuery@1` and `AnthropicAiQuery@1`: the same list guards every MCP path (node `mcpServerUrl`, AiConfiguration
    `McpServerUrl`, McpConfiguration `ServerUrl` with a service-account or caller identity) before a token is
    acquired. A refused server gets no token and no call; one warning names the host and the setting, and the query
    runs without its tools, as it does for an MCP URL without an identity. An McpConfiguration's own `AccessToken` and a
    public server are not platform identities and stay unrestricted.
  - MCP calls of all three nodes follow no redirect: a 307 would repeat the tool arguments and the session id at a
    host the allow-list never saw. A 3xx now fails `McpToolCall@1` with its status and leaves a query without that
    server's tools. octo-mcp-service sends none; an McpConfiguration whose server redirects (for example to a trailing
    slash) needs the final URL in `ServerUrl`. Tests: `McpHttpClientTests`.
  - Residual limit: whoever may edit a tenant's AiConfiguration and pipeline still picks which listed server and which
    linked service account a node uses. Tests: `McpToolCallNodeEndpointTests`, `McpServerAllowListTests`,
    `LlmQueryEngineMcpAllowListTests`, `AnthropicAiQueryNodeMcpIdentityTests`, `LlmQueryNodeSecretMaskingTests`,
    `McpToolCallNodeIntegrationTests`, `tests/chart/test-chart.sh`.

### Fixed (SimulateEnergyMeasurements reads its anchors in bounded pages)

- AB#11254 (Feature AB#10603): `SimulateEnergyMeasurements@1` and `@2` read their EnergyMeasurement anchors (before:
  take `int.MaxValue`) and the anchors' parent metering points (before: no take) through `RtReadPaging` in pages of
  at most `RuntimeReadGuard:MaxTake`, so the runtime read guard no longer logs event 41001 for them. The reads are
  never capped or refused (also not in mode `Enforce` with `DefaultTake` / `MaxResultTake` below the anchor count):
  the simulation needs every anchor, and the output is unchanged. No pipeline configuration or CK model change.
  Tests: `SimulateEnergyMeasurementsPagedReadTests`; the integration test
  `SimulateEnergyMeasurements_ReadsTheWholeType_WarnsOnce_AndCountsOnce` (it pinned the former 41001) is replaced by
  `SimulateEnergyMeasurements_ReadsInBoundedPages_NeverCappedOrRefused_EveryAnchor` (Off reference against Warn and
  Enforce, with a live-guard control in each mode).

### Fixed (SDK nodes read whole CK types and archive anchors in bounded pages)

- AB#11213, AB#11215 (Feature AB#10603): nodes that need every entity of a CK type now read it in pages of at most
  `RuntimeReadGuard:MaxTake` (default 1000) through `RtReadPaging` (AB#10354) instead of one read without take or
  with take `int.MaxValue`, so the runtime read guard no longer logs event 41001 for them. The result stays complete:
  these reads are never capped or refused (also not in mode `Enforce` with `DefaultTake` / `MaxResultTake`), because
  the nodes have no `take` option and a cut result would be wrong without notice. Nodes:
  `AllocateCommunityEnergy@1`, `CommunityEnergyBalance@1`, `PrepareMeterReadings@1` (consumers, producers,
  participation periods, input anchors; the association targets of periods and anchors are paged per origin as in
  `GetAssociationTargets@1`), `GenerateDataPointMappings@1` (containers, targets, controls, direct-mapping targets),
  `ExportDataPointMappings@1` and `BuildMappingTargets@1` (all DataPointMappings), `ImportFromExcel@1` (well-known-name
  lookup), `SaveTimeRangeSeriesInArchive@1` (anchor lookup by well-known name; duplicates of a name stay visible
  and resolve to the same anchor, the lowest RtId, as before) and `RegisterSelfReportedMeteringPoint@1` (metering
  point by number in both directions, customer by well-known name, city by zip code; the anchors, participation
  periods, facility and facility parents of an existing point paged per origin). Pages are read in a total order (the engine's `_id`
  tiebreak); a read that needs more than one page logs the information event 41101. No pipeline configuration, CK
  model or archive change. Tests: `PagedReadRepository` (helper), `CommunityMemberLoaderPagingTests`,
  `GenerateDataPointMappingsNodeTests`, `ExportDataPointMappingsNodeTests`, `BuildMappingTargetsNodePagingTests`,
  `WellKnownNameLoaderPagingTests`, `SaveTimeRangeSeriesInArchivePagedAnchorTests`,
  `RegisterSelfReportedMeteringPointNodeTests`.

### Fixed (bounded folder-root lookup of the file nodes)

- AB#11191 (Feature AB#10603): `CreateZipArchive@1` (with `persistAsFileSystemItem: true`) and
  `CreateFileSystemUpdate@1` read their folder root (`System.Files/FolderRoot`, fallback
  `System.Reporting/FolderRoot`) by well-known name with an explicit bound (skip 0, take 2) instead of no take. The
  runtime read guard no longer logs event 41001 for these nodes (e.g. every BMD handover export) and Enforce does not
  refuse the read. The well-known name is unique, so the result is the same root as before; take 2 keeps a duplicate
  root detected as ambiguous. The item lookups behind `GetFileSystemContent@1` and `ToDiscord@1` read by RtId and
  were already bounded. No pipeline configuration or CK model change. Tests: `FileSystemTransitionTests`.

### Added (chart: lower bound of the node read guard mode)

- AB#11142 (Feature AB#10603): the chart reads `runtimeReadGuard.minimumMode`, the lower bound the communication
  operator passes with `--set` from the cluster's read guard mode (AB#11141), and renders the higher of
  `runtimeReadGuard.mode` and the bound as `OCTO_RUNTIMEREADGUARD__MODE` (`Off` < `Warn` < `Enforce`), so a per-adapter
  ValueOverride can raise the mode but never lower it below the cluster's. `runtimeReadGuard.mode` and the bound now
  fail the render for anything but `Off`, `Warn` or `Enforce` (any letter case, rendered canonically; an unquoted
  `Off` stays `Off`); before, an unknown mode was rendered and the engine ran it as `Warn`. Without the bound the
  chart renders what it rendered before (default `Warn`, `maxTake` 1000, no caps). Tests: `tests/chart/test-chart.sh`.

### Fixed (FromHttpRequest@2 JSON media types)

- AB#10889: **FromHttpRequest@2: JSON bodies with media-type parameters or +json are now parsed (was: raw string).**
  The media type is compared without its parameters (RFC 9110, section 8.3.1) and case-insensitively, so
  `application/json; charset=utf-8` (the .NET `HttpClient` default for `JsonContent`) and `application/*+json` reach
  the pipeline as parsed `$.body` like `application/json`, without `contentType` and `contentLength`. A body that is no
  valid JSON keeps the text shape it had. Other content types are unchanged. `FromHttpRequest@1` and `FromTeamsBot@1`
  keep the exact comparison (released versions keep their behaviour). Closes the duplicate AB#7176. Tests:
  `FromHttpRequestJsonMediaTypeTests`.

### Changed (LlmQuery@1 model precedence)

- AB#11087: **Behaviour change.** `LlmQuery@1` now uses the model the pipeline names: node `model`, then the prompt
  template's `DefaultModelId`, then the AiConfiguration's `aiModel`, which stays required on the CK and is the default.
  Before, the template and `aiModel` won over the node, so the node's `model` never applied. Pipelines that set their
  own `model` (or use a template with a model) different from their configuration's `aiModel` now run with that model
  instead of the configuration's, so one AiConfiguration and key can serve several models. The same order holds with
  `keySource: Central`. Without any model the node fails before any request, and the message names the three sources
  in the new order. Every run logs the chosen model and its source (node, template or configuration) once at
  Information, never the key. `AnthropicAiQuery@1` is unchanged. `maxTokens` and
  `temperature` keep their order (template, AiConfiguration, node). Tests: `LlmQueryModelPrecedenceTests`,
  `LlmQueryNodeCentralKeyTests`.

### Fixed (MCP and LLM error messages)

- AB#10627: `McpToolCall@1` no longer quotes the MCP server's answer in its error when the answer is an HTTP error or
  carries no JSON-RPC result (the `initialize` handshake included): the message names status, the standard name of
  the status code (never the server's reason phrase), content type and length only, since the body of a wrong endpoint
  can echo the request. Only a well-formed JSON-RPC error answering the request (`jsonrpc` "2.0", the request's `id`,
  an integer `code` and a text `message`) is quoted, masked and cut to 300 characters; a gateway's JSON error envelope
  without them is treated like any other body. `isError` tool results keep their message. `LlmQuery@1` already
  reported a refused handshake this way. Tests: `McpToolCallNodeTests.AnAnswerWithoutJsonRpc_IsNamedByStatusTypeAndLength_NeverByItsBody`,
  `AJsonErrorThatIsNoJsonRpcAnswer_IsNeverQuoted`, `AWellFormedJsonRpcError_IsQuotedMaskedAndCut`,
  `TheServersReasonPhrase_IsNeverQuoted_OnlyTheStandardName`. A body that repeats an object key anywhere is no
  JSON-RPC answer either and takes the same path; before, it failed the node with an `ArgumentException` that named
  the server's key and bypassed `continueOnError`. Every parser failure counts as "not JSON", and a `type` or `text` of
  another JSON kind in a content item is skipped instead of throwing. A tool's text payload with a repeated key is
  written with the last value. Tests: `ABodyWithARepeatedKey_IsNoJsonRpcAnswer_AndNeverNamesTheKey`,
  `AToolTextWithARepeatedKey_IsWrittenWithTheLastValue`,
  `AContentItemWithATypeOrTextOfAnotherKind_IsSkippedOrEmpty_NeverAnError`.
- AB#10627: `LlmQuery@1` no longer gives the provider-mismatch hint for a 404 whose provider error envelope names an
  unknown model (OpenAI `model_not_found`, Anthropic `not_found_error` with a `model:` message, Ollama's
  `model "x" not found`); the provider's answer passes unchanged. Only the envelope decides, never the host or a
  gateway page, and a 405 always keeps the hint. Tests: `LlmQueryNodeTests.AnUnknownModel_Is404WithoutTheProviderMismatchHint_AndKeepsTheProviderAnswer`,
  `ANotFoundWithoutAnUnknownModelEnvelope_KeepsTheProviderMismatchHint`, `NamesAnUnknownModel_ReadsOnlyTheProviderEnvelopeOfA404`.

### Added (jsonSchema without constrained decoding)

- AB#10917: `AnthropicAiQuery@1` and `LlmQuery@1` take `schemaEnforcement` (`provider`, the default and the behaviour
  before, or `validateOnly`; case-insensitive, any other value is refused when the pipeline is read, naming both).
  With `validateOnly` no schema and no response format go to the provider (no `output_config` / `response_format`, in
  the initial call and in repair calls); the schema is still parsed before the first call and named in the prompt,
  and the answer goes through the same deterministic repair, schema validation, bounded repair calls and JSONPath
  error as before. With `provider` and the Anthropic Messages API (`AnthropicAiQuery@1`, `LlmQuery@1` with provider
  `Anthropic`, also via `baseUrl` or `keySource: Central`) a prepared schema with more than 24 optional or more than
  16 union-typed properties (counted over all object schemas; optional = not in `required`, union = `type` array or
  `anyOf`) now runs validate-only with one Info line naming the counts and the limits, instead of the provider's
  HTTP 400; at or under the limits nothing changes, and OpenAI-compatible endpoints always get their schema. Tests:
  `AiQuerySchemaEnforcementTests`.

### Added (PDF to OpenAI-compatible endpoints)

- AB#10750: `LlmQuery@1` takes `allowPdfAttachments` (default `false`). With provider `OpenAiCompatible` it sends a PDF
  attachment as a Chat Completions `file` part (`filename` from the data path, e.g. `upload_scan.pdf`, base64 data);
  images and PDFs keep their order and `maxPdfPages` applies. Without it a PDF still fails the node before the call,
  and the message now names the option. An HTTP 400 to a request with a PDF fails the node saying the endpoint
  "probably does not accept PDF files", without the endpoint's answer, whatever its wording (endpoints that only answer
  with a request schema check on the content part `type` included); an input over the context window and a refused
  temperature keep their own messages, and a 400 to a request without a PDF is unchanged. This holds only for the
  request that first sends the PDF: a 400 in a later tool round (the PDF is sent again after the model's tool calls)
  keeps the provider's message with its answer. Provider `Anthropic` ignores the option.
- AB#10750: an error answer that is an array of exactly one provider error object (Google's OpenAI-compatible endpoint
  answers every error so) counts as the provider's own error, for both chat clients: the status messages (429, 503,
  ...) apply as to the object form, and it is no longer reported as a gateway/ingress answer; the OpenAI-compatible
  client also reads a refused temperature from it. An array of several elements stays a gateway/ingress answer. With
  provider `OpenAiCompatible`, an HTTP 400 to a request with a PDF is the PDF refusal before the gateway rule. Tests: `LlmQueryAttachmentTests`.

### Added (central key on LlmQuery@1)

- AB#10733: `LlmQuery@1` takes `keySource: Central` (default `Configured`, unchanged), like `AnthropicAiQuery@1`:
  every model call goes to the AI service's LLM gateway (`Adapter:LlmGatewayUrl` + `/llm/anthropic/v1/messages`)
  with the pipeline service account's `ai.llm.invoke` token and no key; the gateway meters it against the tenant's
  cap and its refusals fail the node with their code, without a retry. Before any request and any token the node
  refuses a `provider` other than `Anthropic`, an AiConfiguration that sets `apiKey`, `baseUrl` or
  `providerEndpoint` (named, never printed) and a missing or malformed gateway URL; these errors and a missing
  gateway token honour `continueOnError`, and the node never falls back to a tenant key. The gateway URL rule is
  shared with `AnthropicAiQuery@1` (`LlmGatewayAccess.TryCreate`). Tests: `LlmQueryNodeCentralKeyTests`.
- AB#10733: on `keySource: Central`, `LlmQuery@1` fetches the gateway token right before every model call (the token
  service keeps it cached while valid), so a tool loop that outlasts one token sends a valid bearer; an undefined
  `keySource` value is refused when the definition is read, and a whitespace-only `providerEndpoint` stays a conflict
  on the Central path, as its own reader treats it as set.
- AB#10733: docs: the `nodes-transform.md` bullet of `LlmQuery@1` says that the AiConfiguration's `apiKey` goes to
  its `baseUrl` when one is set; the developer guide has the central key and the migration notes from
  `AnthropicAiQuery@1`. The test of McpConfigurations winning over the legacy MCP settings now also requires that an
  MCP request happened.

### Added (McpConfiguration)

- AB#10627: `LlmQuery@1` takes `mcpConfigurationNames`, one or several `System.Communication/McpConfiguration`s
  (4.28.0). Each brings the full MCP endpoint URL (used as is, so public servers such as DeepWiki or Context7 work),
  the identity (its service account, or its Secret `AccessToken` as bearer token, or none for a public server; both
  set fails the run; the URL must be https, plain http only on a loopback address, with or without a credential;
  every named configuration is checked before the first token exchange or MCP call, and a refusal names the rule,
  never the value; caller delegation only when `AllowCallerDelegation` is true and a service account is set) and the tenant admin's tool ceiling (`AllowAllTools` or `AllowedToolNames`; false
  with an empty list = no tools). The node's `mcpToolNames` narrows across all servers and can never widen a ceiling; a
  tool name several servers offer is offered as `{configurationName}__{toolName}`; a tool call outside the offered set
  is refused, logged and never reaches a server; a tool whose plain name another server's prefixed tool already has
  is left out with a warning. A name the pipeline does not know (no such configuration or no
  'Uses' association) fails the run before any MCP or model call, like a missing AiConfiguration (`continueOnError`
  applies). A configuration of another type, without URL, allowing no tools (`AllowAllTools` off and an empty
  `AllowedToolNames`) or refusing delegation gets no MCP call and one warning; with `AllowAllTools` on a stored
  `AllowedToolNames` is ignored. A `tools/list` answer that is not MCP (HTTP error status, no JSON-RPC, a JSON-RPC
  error) gets one warning naming the host and the status or reason, never the body or a header (also for
  `AnthropicAiQuery@1`, whose warning carried a body excerpt); a refused MCP `initialize` is named by host and HTTP
  status only, and no `tools/list` body is logged at debug level either. `LlmQuery@1` failure messages name the model and the
  provider instead of Claude (`AnthropicAiQuery@1` keeps its wording). Without `mcpConfigurationNames` the legacy
  `mcpServerUrl` / `mcpServiceAccountConfigName` / `mcpToolNames` path is unchanged; with both set a warning names the
  ignored legacy settings.

### Added (AiConfiguration endpoint)

- AB#10626: `LlmQuery@1` reads the plain `baseUrl` of the AiConfiguration (System.Communication 4.28.0, the form's
  "Endpoint URL") and sends the AiConfiguration's `apiKey` there, or no key when it has none (a local Ollama).
  Precedence: a set and readable `providerEndpoint` > `baseUrl` + `apiKey` > `apiKey` alone (provider default); with
  both set one warning names both attributes and the winner. The URL follows the `LlmBaseUrl` rule and fails before
  any request, naming the rule and never the value (a key pasted into the Endpoint URL stays out of the log).
  `LlmBaseUrl.TryParse` has an overload that names what would leave without TLS. `OpenAiCompatible` without an endpoint names the Endpoint URL; an HTTP 404/405 at a configured endpoint
  names the node option `provider` and the host, with a hint on the Endpoint URL's path (usually ending in /v1), without a retry. `AnthropicAiQuery@1` is unchanged and ignores
  `baseUrl`.
- AB#10566: `LlmQuery@1` takes a temperature from 0.0 to 2.0 (Anthropic accepts 0–1, OpenAI-compatible endpoints
  0–2): its option `temperature` and the AiConfiguration's `temperature` up to 2.0 are no longer refused or ignored;
  the provider refuses what it does not accept. Prompt templates and `AnthropicAiQuery@1` keep 0.0 to 1.0
  (`LlmQueryOptions.MaxTemperature`).

### Fixed

- AB#10713 (Feature AB#8793): the runtime read cap is consistent and fails closed in `Enforce`. The chart refuses a
  fractional `runtimeReadGuard.maxTake` / `defaultTake` / `maxResultTake` (`250.5` rendered as 250 before) and a value
  above 2147483647 (the engine's binding of the whole section failed) or a string with a leading zero (`"08"` was read
  as octal and rendered 0, which the engine treats as unset). With `Enforce`, `MaxTake` 1000, `DefaultTake`
  2000 and no `MaxResultTake` an omitted take reads at most 1000, as an explicit take may (needs
  octo-construction-kit-engine-mongodb with AB#10713). `RtReadPaging` refuses node reads without take or above the page
  size when `Enforce` is configured but the host did not register `RuntimeReadCapPolicy` (error event 41102, once).
  The adapter validates the section at start (`RuntimeReadGuardStartupValidation`), so 41002 is logged before the
  first read.
  Bug fix that also affects `Warn`: an unbindable `RuntimeReadGuard` section no longer fails every paged node read
  through `RtReadPaging.PageSize`; the page size is then the default 1000. The public three-parameter constructor of
  `RtReadPaging` stays (binary compatibility for compiled adapters). Shipped defaults are unchanged (`Warn`, no
  caps). Tests: `RtReadPagingCapTests`, `RuntimeReadGuardRegistrationTests`, node tests of `GetRtEntitiesByType@1` and
  `GetQueryById@1`, `tests/chart/test-chart.sh`.

### Added

- AB#8911 (Feature AB#8793): operators can cap the runtime reads of `GetRtEntitiesByType@1` (by type, also per tenant
  under `targetTenants`) and `GetQueryById@1` (simple runtime queries). Configuration
  `RuntimeReadGuard`: `Mode` `Off` | `Warn` | `Enforce`, new `DefaultTake` and `MaxResultTake` (helm
  `runtimeReadGuard.defaultTake` / `runtimeReadGuard.maxResultTake`, rendered as `OCTO_RUNTIMEREADGUARD__DEFAULTTAKE` /
  `__MAXRESULTTAKE` only when set; a value that is not a whole number of at least 1 fails the render). Shipped defaults
  are unchanged (`Warn`, no caps): every result stays complete. With `DefaultTake` a read without take uses it; with
  `MaxResultTake` a higher take is cut in `Warn`; both log warning 41003 once per execution and node and count
  `octo.engine.runtime_read.unbounded` with `mode=capped`. In `Enforce` a read without take (and without
  `DefaultTake`) or above `MaxResultTake` (else `MaxTake`) fails the node with `RUNTIME_READ_UNBOUNDED` (node type,
  path, CK type, take, limit) before anything is read, counted with `mode=enforce`. The cap is decided before paging,
  so pages never sum beyond it. Not capped: `GetRtEntitiesByWellKnownName@1` (bounded by the names it resolves; a cut
  result would turn existing names into insert operations), interface reads, aggregation queries,
  `GetAssociationTargets@1` (no take option) and internal reads of other nodes. `MaxResultTake` is a new name on purpose: `MaxTake` stays the guard's
  bound and page size, which the chart renders on every cluster. Rollout: Warn everywhere, caps per environment after
  the affected pipelines (information event 41101 names the node reads above `MaxTake`) got an explicit take, Enforce last; each a separate values change. Needs
  octo-construction-kit-engine-mongodb with `RuntimeReadCapPolicy`. Tests: `RtReadPagingCapTests`,
  `tests/chart/test-chart.sh`.

### Fixed

- AB#10031 Fix: the LLM golden-request unit tests pass on Windows, and the default `JsonFormatSample` of
  `AnthropicAiQuery@1` has `\n` line ends on every build host. A raw string literal takes the line ends of the source
  file, and a Windows checkout with `core.autocrlf` makes them `\r\n`. In the tests, the multi-line `JsonFormatSample` and
  `JsonSchema` of `AnthropicAiQueryGoldenScenario` therefore grew the request bodies by 6 and 16 bytes. They are now
  normalised to `\n`, as a pipeline configuration read from YAML always is. In the product, the node's default sample
  (used when a pipeline sets none) is normalised the same way, so a build from a Windows checkout sends the same prompt
  bytes as the Linux build. The CI packages are unchanged. Test: `AnthropicAiQueryConfigurationTests`. `.gitattributes`
  pins the recorded golden files to LF. The byte-exact comparison is unchanged.

- AB#10636 Fix (security): no adapter log line names a subject (`sub`) any more: the leased execution of a verified
  caller names its client id, the channel caller binder and the e-mail, EntraID and phone directories name the trust and
  role count only, the subject lookup no longer names an unresolved id, the service-account identity line drops the
  subject, the cross-tenant proof request's text names the client instead of the subject, and the pipeline node
  messages of `ResolveNotificationChannel@1` and `WriteVerifiedCaller@1` no longer name the user's id. The notification
  nodes name a recipient by e-mail, user name or `preference <rtId>`, never the subject id (also the "recipient no
  longer exists" error, which now reads "The user of recipient '<preference rtId>' …"); `PrepareNotification@1` and
  the takeover warning and event of `CommitNotificationState@1` share one label (`PrepareNotificationNode.RecipientLabel`),
  so one recipient has one name. The preferred-channel resolver names only the binding id (a user's runtime id is its
  subject), and a failed event write no longer logs the event text. Tests: `NoSubjectLogLineTests`,
  `NoSubjectNodeMessageTests` (every `ResolveNotificationChannel@1` message, `WriteVerifiedCaller@1`, the
  `CommitNotificationState@1` takeover), `ServiceAccountTokenServiceTests` (identity line),
  `LeasedPipelineWorkItemFailureKindTests`, `NotificationEngineNodesIntegrationTests`.
- **AB#10686** — `CreateUpdateInfo@1` honours `generateRtId: true` without `rtIdPath`: an `INSERT` gets its runtime
  id in the node, so `RtEntity.RtId` of the update info is the id the entity is stored with and a later
  `CreateAssociationUpdate@1` links the new entity (before, it read `000000000000000000000000` or no id, and every run
  after the first failed on the role's multiplicity). With `rtIdPath` nothing changes; `UPDATE` and `DELETE` without an
  id still fail with "RtId is not set". `CreateFileSystemUpdate@1` was not affected (its new item always has an
  id); the description of its `generateRtId`, which has no effect there, now says so.
- **AB#10592** (security) — pipeline sessions carry the client id of the acting token: a verified bearer
  caller's (`VerifiedPrincipal.ClientId`, set by `FromHttpRequest`), the service account's
  (`ServiceAccountIdentity.ClientId`) and the cross-tenant proofs'. The engine's write-guard log lines name the client,
  never the `sub`; the resolver's debug line and the `FromHttpRequest` authorization lines (allowed / denied) name the
  token kind and client instead of the subject, with sanitized role names (the tenant's event store keeps the subject).
  `ServiceAccountIdentity.ClientId` is an init-only member, so the record's constructor stays binary compatible. Callers
  resolved without a token (directory channels, `FromExecutePipelineCommand`) name `none`.

### Security

- AB#10577: the chart renders the mode of the engine's per-type writer sets as
  `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE` (engine `DataPermissions:DefaultWriters:TypeRolesMode`; in
  `Enforce` the deploy-deciding System.Communication types are written only with CommunicationManagement or
  TenantManagement, message 179). Values: `dataPermissions.typeRolesMode` (`Off`, `AuditOnly`, `Enforce`) and
  `dataPermissions.minimumTypeRolesMode`, the lower bound the communication operator sets with `--set` from the
  cluster's `operator.typeRolesMode`. Both empty (default) render nothing, so the engine default `AuditOnly` stays and no
  adapter changes. Otherwise the adapter runs the higher of the two, with `AuditOnly` as the floor when no bound is set:
  a per-adapter value can raise the mode, never lower it (without a cluster mode the operator enforces the `AuditOnly`
  floor on the rendered release, as the chart cannot tell a workload's own bound from the operator's). Any other value,
  a YAML boolean (quote `"Off"`) or a number
  fails the render (`tests/chart/test-chart.sh`).
- AB#10093: the chart renders the mode of the runtime engine's default writer rule as
  `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE` (engine `DataPermissions:DefaultWriters:Mode`): in `Enforce` a caller
  without a role of the type's writer set cannot write entities of a type no enforced data policy governs (message 178);
  `AuditOnly` (default, same as the engine default) only logs. Values: `dataPermissions.defaultWriteMode` (`Off`,
  `AuditOnly`, `Enforce`; unset or `""` = `AuditOnly`) and `dataPermissions.minimumWriteMode`, the lower bound the
  communication operator sets with `--set` from the cluster's mode: the adapter runs the higher of the two, so a
  per-adapter value can raise the mode but never lower it below the cluster's. Any other value, a YAML boolean (write
  `"Off"` in quotes), a number, another key under `dataPermissions` or a `dataPermissions` that is not a map fails the
  render (`tests/chart/test-chart.sh`). The adapter picks the engine with the rule up through `OctoCoreLibVersion`.
- AB#10420 (security, follow-up of AB#10404): plain http to the asset repository URI is accepted only for `<service>.<namespace>(.<label>)*.svc.cluster.local`. A bare service name (`http://asset-repo/`) and a short `*.svc` name (`http://asset-repo.octo.svc/`) are refused now: they go through the DNS search domains of the node (`ndots:5`) and can resolve to an off-cluster host, which would receive the service-account token in clear text. No cluster uses them (every value is `*.svc.cluster.local` or https). Same rule in the operator, the mesh adapter, the adapter chart and the operator chart (octo-helm-core). Residual risk the URL cannot close: every name with fewer than `ndots` (5) dots, `<service>.<namespace>.svc.cluster.local` included, is first tried with the search domains of the pod and the node, also for an existing Service, so a search domain with a wildcard record can answer before the cluster DNS; an ExternalName Service under that name points at an external host. Prefer https; a cluster domain other than `cluster.local` needs https. Chart and adapter runtime refuse such a value (also as a per-adapter ValueOverride); tests: `AssetRepositoryUriPolicyTests`, `PipelineDeployMethodClientTests`, `tests/chart/test-chart.sh`.
- AB#10404: the asset repository URI `DeployPipeline@1` sends the service account's token to must be https unless the host is cluster-internal (`*.svc`, `*.svc.cluster.local`, bare service name); the host has only letters, digits, `.` and `-` with an optional numeric port, no user info, query, fragment or blank. The chart refuses other values at render time (also a per-adapter ValueOverride of `assetRepositoryServiceUri`); the adapter refuses a value set outside the chart: one ERROR line at startup without the value, and the node fails without acquiring or sending the token and without falling back to REST. Same rule as the operator chart (octo-helm-core #56) and the communication operator.

### Changed

- AB#10354 (Feature AB#8793): `GetRtEntitiesByType@1` (by type, also per tenant under `targetTenants`),
  `GetRtEntitiesByWellKnownName@1`, `GetQueryById@1` (simple runtime queries) and `GetAssociationTargets@1` read
  in bounded pages when `take` is missing or above `RuntimeReadGuard:MaxTake` (helm `runtimeReadGuard.maxTake`,
  default 1000): every read they send has a take of at most that page size, so the read guard of AB#9824 no longer
  reports them (event 41001) and Enforce (AB#8903) needs no pipeline change. Results are unchanged: the same entities,
  the same `TotalCount`; an explicit `skip`/`take` keeps its meaning, and a take at or below the page size is one read
  as before. `GetAssociationTargets@1` reads skip/take per origin in rounds; origins whose targets are complete are
  not read again; `graphDirection: Any` reads inbound and outbound each in its own rounds and merges them per origin
  as the engine does (inbound first, every target once, totals summed). A paged read with a caller sort gets `rtId` as its last sort key (a total order across pages); an
  unsorted paged read is ordered by `_id` (the set is unchanged; the order of an unsorted read without take may differ
  from the former natural order); for `GetAssociationTargets@1` without `sortOrders` an origin whose targets fit into
  one page keeps the association order, an origin with more targets is read again from the start in `rtId` order. A read that needed more than one page logs one information event 41101
  `MeshAdapter.PagedRuntimeRead` with node, tenant, CK type, total and pages, so large totals stay visible; a cap on the
  total stays with AB#8911. Interface reads (`ckInterfaceId`, take required) and aggregation queries are unchanged.

### Fixed

- AB#10354 (unrelated portability fix): the prompt text `AnthropicAiQuery`/`LlmQuery` send to the model (prompt
  builder, context, JSON schema repair prompt, MCP tool result text) breaks lines with `\n` on every host; it used
  `Environment.NewLine`, so an adapter on Windows sent `\r\n`. Linux hosts send the same bytes as before (golden
  request files unchanged); the golden request tests now also pass on Windows.

### Added

- AB#9941: a run the SDK node `Fail@1` ends on purpose is an expected outcome here too: the adapter logs the
  orchestrator's one warning line with node path and message and nothing at error level. The trigger context,
  `HttpRequestService`, both HTTP triggers, the leased run and every trigger that logs a failed run go through the SDK's
  `PipelineRunFailureLogging`. The execution is still reported `Failed` with the message, an HTTP route still answers
  500 with it in `errorMessage`, and a leased run still releases with it and the failure kind `Failed`.
  A leased run also keeps the `OutputData` set before the failure, as a dedicated adapter does. `FromSignal@1` and
  `FromMicrosoftGraph@1` count such a batch as processed (no error status line, no 30 s error back-off), and
  `FromTeamsBot@1` reports `last activity failed on purpose: <message>` instead of an error line.
- `DeployPipeline@1` deploys through the CK method `System.Communication/Pipeline.Deploy-1` when the adapter knows its
  asset repository (`Adapter:AssetRepositoryServicesUri`, chart value `assetRepositoryServiceUri`, AB#9563); without it
  the REST call stays exactly as before (per adapter, no global flag; one INFO line at startup names the path). A
  refused call (`METHOD_FORBIDDEN`) or a declared error fails the node with the method's code and message. Chart:
  `OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI` is rendered only when set; a value that is not an absolute http(s) URL
  fails the render (`tests/chart/test-chart.sh`). Needs octo-communication-sdk with `AdapterOptions.AssetRepositoryServicesUri`.

- AB#10289 (Feature AB#8682): `GenerateAndStoreReport@1` has the optional property `outputFormat` (`Pdf` default,
  `PdfA`, `Xlsx`, `Docx`, case-insensitive; null or left out is `Pdf`). Pdf sends no parameter, as before. Any other
  format is sent as `outputFormat` and the report service must confirm exactly that format; a missing, null or
  different confirmation, any failed request (status, exception, timeout) and a failure while processing the answer
  fail the execution with an error naming the format and the cause, and nothing is stored at `targetPath`. For Pdf
  the earlier behaviour is unchanged (HTTP errors are logged and stop the branch). A report parameter named
  `outputFormat` is refused (see Breaking).

- AB#10274: tests pin that every non-system pipeline session (verified caller, service account, caller-less fall-back to
  the service account) carries no principal kind and no write channel, from the identity resolver through to the session
  the node opens. System.Communication 4.22.0 relies on it: its workload and Helm repository types refuse a non-system
  session without `Interactive` or `Client` (message 144). System sessions (`identity: System`, `ApplyChanges@1`, a pipeline
  without a service account) are not restricted by `writeAccess`; the controller's deploy-time elevation gate covers them.
  Setting a principal kind for pipeline sessions has to be decided together with those types
  (`PipelineIdentityMatrixTests.APipelineSession_CarriesNoPrincipalKind`,
  `MeshEtlContextIdentitySelectionTests.NonSystemIdentities_PassTheResolversContextOnUnchanged`).
- AB#10172 (Feature AB#8674): the mesh adapter offers `PostgreSqlWrite@1` of `Meshmakers.Octo.Sdk.PostgreSqlNodes`
  (communication SDK): upsert or delete rows of an external PostgreSQL table by key columns, one batch in one
  transaction. An error rolls the batch back and fails the execution with the SQLSTATE. The password reaches no log,
  execution result or error, and logs and errors are built without row values (limits for constraint names chosen by a
  trigger: `octo-communication-sdk/docs/postgresql-write.md`). Listed in `DryRunHonouredLoadNodes`. The connection comes
  from a `System.Communication/PostgreSqlConfiguration`. Needs the communication SDK package of this change.
- AB#9824: unbounded runtime-entity reads of pipeline nodes become visible in Dash0, no behaviour change. The adapter
  registers the engine's runtime read guard (`AddRuntimeReadGuard`): a node that reads without `take` or with a `take`
  above `RuntimeReadGuard:MaxTake` (default 1000, `int.MaxValue` included) logs one warning per execution and node
  ("Unbounded runtime-entity read", with tenant, pipeline, data flow, node type and path, CK type, take and returned
  count) and counts `octo.engine.runtime_read.unbounded`. Configuration: section `RuntimeReadGuard` (`Mode` `Off` |
  `Warn`, default `Warn`; an invalid value is logged and treated as `Warn`), helm `runtimeReadGuard.mode` /
  `runtimeReadGuard.maxTake` (rendered as `OCTO_RUNTIMEREADGUARD__MODE` / `__MAXTAKE`; an unquoted `mode: Off` in a
  values file renders `Off`, a large `maxTake` an integer; a `maxTake` that is not a whole number of at least 1 fails
  the render). Reads, results and errors are unchanged; there is no cap (that is AB#8911). The section is bound only when the host has an `IConfiguration`, so a
  host without one runs with the defaults. A pooled adapter drops the guard's tenant-keyed log throttle when a lease
  ends; the counter series stay (tenant label, cumulative). Integration tests per reading node:
  `RuntimeReadGuardPipelineTests`.

### Breaking

- `GenerateAndStoreReport@1` refuses a report parameter named `outputFormat` (any case) with a configuration error,
  for every output format (AB#10289). The report service now reads `outputFormat` as the output format, so such a
  parameter would select a format the node does not verify. Migration: set the node property `outputFormat`, or rename
  the report parameter in the report definition and the pipeline.
- `IServiceAccountTokenService.AcquireServiceAccountIdentityAsync(credentials, cancellationToken)` now requires the
  pipeline's tenant: `AcquireServiceAccountIdentityAsync(credentials, pipelineTenantId, cancellationToken)` (AB#9776,
  security: the roles of a foreign tenant must never be applied to the pipeline's repository; an empty value or
  credentials naming another tenant answer `null`). Migration: pass the tenant of the pipeline the identity is
  resolved for, e.g. `AcquireServiceAccountIdentityAsync(credentials, etlContext.TenantId, ct)`; implementations of
  the interface add the parameter.

### Changed

- `AnthropicAiQuery@1` and `LlmQuery@1` downscale large image attachments by default (AB#10111): a JPEG, PNG or
  WebP whose long edge is above the new option `maxImageDimension` (default 1568 px, the standard resolution tier of
  the Anthropic vision models; up to 2576 on models with the high-resolution tier) is turned upright (EXIF
  orientation), resized with its aspect ratio kept, stripped of metadata, flattened on white and sent as JPEG with
  `imageJpegQuality` (default 85). A 3072x4096 receipt photo of 4.45 MiB goes out as 1176x1568, 211 KiB (281 KiB as
  base64), so it passes an ingress body limit of 1 MiB. Smaller images and PDFs are sent unchanged;
  `maxImageDimension: 0` sends every image unchanged as before. The limits `maxAttachmentBytes` and
  `maxTotalAttachmentBytes` now apply to the bytes actually sent; with downscaling on, an item above
  `maxTotalAttachmentBytes` is refused before it is decoded. WebP images are accepted. Text-only requests are
  unchanged. Image library: SkiaSharp (MIT).
- A non-success answer without a provider JSON error (e.g. an nginx 413 HTML page) is reported as coming from a
  gateway/ingress at the endpoint's host, with the status, for 413 that it never reached the provider and the request
  body size, and at most 500 characters of the answer, instead of "Anthropic API error" / "Provider API error" (AB#10111). Answers with a provider JSON
  error keep their messages.

### Added

- `ApplyChanges@1` and `ApplyChanges@2` (AB#9760) fail a write the engine's released-document lock refuses with
  `ReleasedDocumentWriteRefusedException` and the engine's stable code - `RELEASED_DOCUMENT_LOCKED` (message 168),
  `STORNO_REFUSED` (169 to 172) or `DOCUMENT_AUDIT_ENTRY_APPEND_ONLY` (173) - in `ErrorCode` and in the message
  (`[<node path>]: <code>: ...`), for the system session of `@1` and every identity of `@2`; the transaction is aborted
  explicitly (also in `@1`; a failing abort never replaces the refusal), nothing of the batch is written. With
  `targetTenants` each target is its own transaction: a refused target writes nothing and fails with the engine's code
  in its entry of `CrossTenantWriteFailedException`, the other targets keep their committed writes. No second lock: the
  nodes only map the engine's refusal. Needs the engine packages of the same change. Tests:
  `ApplyChangesReleasedDocumentRefusalTests`, `ApplyChangesSyncNodeTests`, `ReleasedDocumentLockPipelineTests`; the
  test CK model gains `ReleasedTestInvoice`. Docs: `docs/nodes-load.md`.
- `GetNumberRangeGapReport@1` (AB#9763) writes the gap report of a number range for one fiscal year (missing numbers
  as intervals, duplicate numbers with every document, irregular numbers) to the target path. A thin mapping of the
  engine method `ITenantRepository.GetNumberRangeGapReportAsync`, read with the session of the node's identity (default
  `Caller`; without a verified principal the pipeline's service account, which sees only the documents its data
  permissions allow, or without one the system session, which sees every document of the range); the session is closed
  before the next node runs. Needs the engine-mongodb packages of the same change. `SessionIdentityClassificationTests` classifies the new
  site and accepts the marker `// Session identity:` besides the work item markers. Docs: `docs/nodes-extract.md`,
  `docs/developer-guide.md`. Tests: `GetNumberRangeGapReportNodeTests`.
- `AnthropicAiQuery@1` and `LlmQuery@1` option `attachmentPaths` (AB#10103): data paths with base64 images or PDFs
  (or arrays of them) the model reads itself, e.g. a photographed receipt when OCR yields no usable text. The type
  comes from the bytes: JPEG and PNG go as `image` blocks, PDF as a native `document` block (no rendering in the
  adapter); any other type, and the new limits `maxAttachments` (20), `maxAttachmentBytes` (3.75 MiB),
  `maxTotalAttachmentBytes` (20 MiB) and `maxPdfPages` (100, all PDFs together), fail the node before the call naming path, limit and
  value. `LlmQuery@1` with provider `OpenAiCompatible` sends images as image parts and refuses a PDF. Without the
  option requests are unchanged.
- `SftpList@1`, `SftpDownload@1`, `SftpUpload@1` and `SftpDelete@1` option `connectRetry` (AB#9569): `maxAttempts`
  (1 to 10, default 1), `backoffBaseSeconds` (default 1, zero or a positive finite number), wait base * 2^(n - 1) s
  after attempt n, at most 60 s. Only what SSH.NET's `Connect` raises is repeated, never a refused host key, a blank
  host, a cancellation, unreadable key material or a failure after the session is open; a slot
  per attempt; with more than one attempt a warning per failed connection attempt, N when all N fail, and a failure
  that is not repeated ends the call after its own warning; the last failure inside the new
  `SftpConnectFailedException`. Unset: one attempt.
- A `FromHttpRequest@2` pipeline can be dry-run (AB#10015): the trigger consumes the controller's dry-run address
  `…-pipeline-{rtId}-http-dry-run` and starts the run with the input as request body, the caller as principal and
  dry-run-honouring load nodes suppressed. A real execute through the command, a request without a caller, a token of
  another tenant and a caller without one of the route's required roles are refused at once. Needs the communication
  controller with AB#10015; nodes outside `DryRunHonouredLoadNodes` still run for real (AB#10016).
- Inbound HTTP routes refuse an agent token (scope `octo_agent`, AB#6054) with `403` and
  `WWW-Authenticate: Bearer error="insufficient_scope", error_code="agent_token_not_accepted"` before the tenant and
  role checks; an agent acts only through its MCP mandate.
- `AnthropicAiQuery@1` option `keySource: Central` (AB#8691): the node calls the AI service's central-key LLM gateway
  (`Adapter:LlmGatewayUrl`) with the pipeline service account's `ai.llm.invoke` token and sends no API key; tool rounds
  and JSON repair calls go the same way. `AiSpendCapReached` and `AiMeterUnavailable` fail the node with messages that
  name cap, spent amount and UTC reset date, or the fail-closed meter. Missing gateway URL or token, or an inline
  `apiKey`, fail before any request. `keySource: Configured` (default) is unchanged.
- Chart value `llmGatewayUrl` (AB#8691) renders `OCTO_ADAPTER__LLMGATEWAYURL`; empty by default (no variable, the
  central-key path fails closed), a value that is not an absolute http(s) URL fails the render. Set it per adapter as a
  ValueOverride (Path `llmGatewayUrl`). Render tests in `tests/chart/test-chart.sh`.

### Changed

- `SftpList@1` takes the time for `MinFileAgeSeconds` once the session is open, right before the listing, in every
  configuration (AB#9569): a file that reaches the age while the node waits for a slot or connects is listed in the
  same run, no longer in the next one.
- NuGet packages raised to the newest version within the .NET 10 line (AB#9597): MailKit and MimeKit 5.0.0,
  Microsoft.ML and Microsoft.ML.TimeSeries 6.0.0, AngleSharp 1.10.5, ModelContextProtocol.AspNetCore 2.4.0,
  SSH.NET 2026.0.1, System.Security.Cryptography.Pkcs 10.0.15, and the test tooling (xunit, Testcontainers 4.17.0,
  Microsoft.NET.Test.Sdk, coverlet, FluentAssertions, TimeProvider.Testing 10.11.1). The IMAP requeue tests now
  intercept `IMailFolder.MoveToAsync(IList<UniqueId>, IMoveRequest, ...)` because MailKit 5 made the single-id
  overload an extension method. IronOcr, PdfSharp and QuestPDF stay on their versions (see the PR for the reasons).
- `DeployPipelineNodeEnabledGuardTests` reach the REST call `ICommunicationServicesClient.DeployPipelineAsync`, which
  octo-sdk marks `[Obsolete]` with communication wave 3 (AB#9052), through two helpers that suppress CS0618 in one
  place (AB#9868), so the test build stays free of warnings. `DeployPipeline@1` keeps the REST deploy until AB#9563;
  the docs note on that (lost when the docs moved to `AGENTS.md`/`docs/`) is back in `docs/nodes-load.md`.

### Fixed

- `GetAssociationTargets@1` no longer fails with "Origin RtIds are not set" when `originRtIdPath` resolves to no
  runtime id, e.g. `$.items[*].rtId` over an empty `items` list (AB#8974). It now writes an empty array to
  `targetPath`, runs no query and continues the pipeline. A node with neither `originRtId` nor `originRtIdPath` set
  still fails with that error, and the other required settings are still checked first.
- Cross-tenant follow-ups (AB#9854). The dry-run intent of an `ApplyChanges@2` sync with a failed target was lost
  (recorded as `null`): `failedTargets` carried the failure's exception, which System.Text.Json cannot serialise. It
  now carries per failed target only `tenantId` and `errorCode`; the plans of the other targets stay. A consolidated
  read with `onRefused: Report` no longer succeeds with every company dropped when the pipeline's service account has
  no token in its own tenant (token endpoint unreachable, account refused): the guard and the identity provider now
  answer `target_unverifiable` instead of `identity_not_provable`, so the execution fails. An identity service that
  answers and refuses the exchange for one company stays `identity_not_provable`: `Report` drops only that company. The uniform
  `CROSS_TENANT_FORBIDDEN` message no longer calls the target "the sibling tenant" (or parent, child): it says access
  to the target tenant is forbidden and names the relation the node configured, the same text for every reason.
- Service-account tokens are accepted only from the adapter's own identity service (AB#9776). The `IssuerUri` and
  `TenantId` of a `ServiceAccountConfiguration` are tenant-editable, and the adapter used to send the service
  account's secret — or, without one, its own client credentials — to whatever issuer was configured, and applied
  the unverified `role` claims of the answer to the pipeline's repository. Now every grant (identity, token,
  delegation) goes to `Adapter:IssuerUri` / `Adapter:AuthorityUrl`; a configured issuer other than empty,
  `{{service.authority}}` or an own name (`Adapter:AdditionalValidIssuers` included) and a `TenantId` other than
  the pipeline's tenant are refused before any request; the issued token's signature is verified against the own
  JWKS (asymmetric algorithms only), its lifetime (`exp` required and not past) and its `iss` and `tenant_id` are
  checked before any claim is used.
  `IServiceAccountTokenService.AcquireServiceAccountIdentityAsync` now takes the pipeline's tenant as a required
  argument. Configurations with an empty or own
  issuer and an empty or own tenant work as before.
- `ApplyChanges@2`: concurrent writers across adapter replicas end in one stored write and a reported conflict
  (AB#9466). A MongoDB WriteConflict (112) is now recognised anywhere in the exception chain (the repository
  wraps it), the transaction is aborted and the write retried up to six times with a short jittered backoff
  (about 0.4 to 0.8 s in total). With `onDuplicateKey: Report` a conflict that outlasts the retries writes the
  flag `true` at `duplicateKeyTargetPath`; without Report it fails the pipeline. Before, the wrapped conflict
  failed the pipeline (a CK method answered `METHOD_HANDLER_FAILED` instead of its declared `CONCURRENT_CHANGE`),
  and exhausted retries ended as a silent success although nothing was written.

### Added

- Consolidated read over the child tenants (AB#9771, Feature AB#8673): `GetRtEntitiesByType@1` and
  `GetRtEntitiesById@1` take the optional `targetTenants` (`relation: Child`, optional `tenantIds`; without the list
  every registered direct child; `onRefused: Fail` (default) or `Report`). Every company is opened through the
  cross-tenant guard before the first read. The output is a multi-tenant result: `Items` (each entity with
  `SourceTenantId`), `TotalCount`, `Tenants` and `RefusedTenants`. `Fail` fails the execution with
  `CROSS_TENANT_FORBIDDEN` naming every refused company and reads nothing; `Report` returns the allowed companies and
  lists the refused ones without their data. The identity `System` and configuration errors always fail. Why a
  pipeline and not GraphQL: docs/cross-tenant-access.md section 4.1c.
- One-way master-data sync into the child tenants (AB#9770, Feature AB#8673): `ApplyChanges@2` takes the optional
  `targetTenants` (`relation: Child`, optional `tenantIds`; without the list every registered direct child). Each
  entity update of the batch becomes, in every target, an idempotent upsert or delete keyed by source tenant and
  source RtId: the copy keeps the source RtId and carries the System record `RtSyncOrigin` (System 2.10.0: source
  tenant, source RtId, sync time), stamped by the node and never taken from the input. An entity of the target
  without that origin, or with another source's origin, is never changed or deleted (the target fails with
  `SYNC_OWNED_ENTITY`). Every target goes through the cross-tenant guard and is written in its own transaction; a
  refused or failed target does not stop the others, and the execution then fails with `CROSS_TENANT_WRITE_FAILED`
  naming every failed target. Outside the sync every writer is refused to set or change `RtSyncOrigin` and to
  update, delete or archive an entity that carries it (`SYNC_OWNED_ENTITY`): the rule is the engine's
  (octo-construction-kit-engine-mongodb `SyncOriginWriteRules`, in the write funnel of every tenant repository, so
  GraphQL, `ApplyChanges@1`/`@2` and system sessions alike); the sync writes with a sync-writer session of the
  pipeline's tenant (`ICrossTenantAccess.OpenSyncWriterSessionAsync`) and the write nodes map the engine's refusal to
  `SyncOriginWriteRefusedException`. Entities without an origin are written as before. Needs System 2.10.0 and
  octo-construction-kit-engine-mongodb with `SyncOriginWriteRules`.
  `FromWatchRtEntity@1` takes the opt-in `includeDeletes` (default `false`: exactly today's events): delete events
  then reach the pipeline with `$.DocumentRtId` (needs octo-construction-kit-engine-mongodb with
  `WatchStreamFilter.IncludeDeleteEvents`, and its normalisation of generated record classes in updates, which the
  update of an existing copy needs), so a deletion in the source removes the copies. A write with a single
  `targetTenant` whose target engine refuses the batch now fails the execution with `CROSS_TENANT_WRITE_FAILED`
  instead of only logging (own-tenant writes unchanged). Node reference: `docs/nodes-load.md`,
  `docs/cross-tenant-access.md` section 4.1b.

- Write into another tenant of the subtree (AB#9769, Feature AB#8673): `ApplyChanges@2` takes the optional
  `targetTenant` (same shape as the read nodes). Every create, update, delete and association change then goes
  through the cross-tenant guard first and is written in one transaction of the target with the session proven there
  (`Caller` or `ServiceAccount`; `System` refused); a refusal fails the execution with `CROSS_TENANT_FORBIDDEN` before
  anything is written, also in a dry run. The write checks judge the batch with the target's CK model and never with
  the run's method marker, so MethodOnly attributes, replaced creates and identity association edges are refused in
  another tenant; an association end the batch does not insert and the target does not hold is refused
  (`cross_tenant_association`). `ApplyChanges@1` has no such setting (the key fails registration). Without the setting
  the node writes its own tenant as before. Node reference: `docs/nodes-load.md`.

- Read another tenant of the subtree (AB#9768, Feature AB#8673): `GetRtEntitiesByType@1`, `GetRtEntitiesById@1` and
  `GetRtEntitiesByWellKnownName@1` take the optional `targetTenant` (`relation: Parent | Sibling | Child`, with
  `tenantId` or `tenantIdPath` for a sibling or child). Every such read goes through the cross-tenant guard and runs on
  the target's repository with the session proven there; Hidden attributes follow the target's CK model; a refusal
  fails the execution with `CROSS_TENANT_FORBIDDEN`. Without the setting the nodes read their own tenant as before.
  A `targetTenant` without a relation is a configuration error (never the parent by default). Node reference:
  `docs/nodes-extract.md`.

- Cross-tenant access guard (AB#9767, design AB#9766, Feature AB#8673): `IMeshEtlContext.OpenTenantAsync` is the
  one door for a node to reach its parent, a sibling or a child tenant (`TenantTargetConfiguration`, relations
  `Parent`, `Sibling`, `Child`). The guard checks the relation on the tenant registry, refuses the system identity
  and the fallback to it, proves the executing identity's right in the target through the identity service (RFC 8693
  exchange for a user caller, and for the pipeline's service account through U's shadow client `xt_{T}_{clientId}`
  of AB#9777; the issued token is verified with the shared AB#9776 verifier: signature, own issuer, lifetime, tenant,
  presenter and subject), checks tenant and generation of the proof and
  only then opens the target's repository; every refusal is `CROSS_TENANT_FORBIDDEN` with one uniform message and the
  reason code in the log. The read nodes use it since AB#9768, `ApplyChanges@2` since AB#9769 (above). An architecture test lists every call
  site that opens a tenant. A target tenant taken from data (`tenantIdPath`) is allowed only for a verified caller:
  with `ServiceAccount`, `System` or `Caller` without a verified caller (fallback to the service account) the guard
  refuses it before reading the path (`data_driven_target_needs_caller`), the run-time counterpart of the
  controller's deploy rule. Design and abuse cases: `docs/cross-tenant-access.md`.

- `DetectStreamDataGaps@1` (AB#9588, PR #129): the missing time ranges `[start, end)` and missing slot counts
  of many series in one windowed stream-data archive over the half-open period `[from, to)`, without a row
  limit (internal batching, per-day COUNT on the storage path of AB#7360, paged row reads). The offset of
  `from`/`to` sets the day boundary; there is no time zone, day start or per-day option.
- `DetectStreamDataGaps@1` validity periods per series (AB#9589): `validityPeriods` (inline list of
  `{rtId, from, to}`) or `validityPeriodsPath` (JSONPath to such objects; a non-empty inline list wins). Each period is
  half-open `[from, to)`, `to` unset is an open end; a series may have several, overlapping or touching ones are
  merged. Only the slots inside `[from, to)` AND inside a series' periods are checked: ranges are cut exactly at
  the validity boundaries (so each range can be re-requested as one valid request, e.g. one EDA CR_REQ_PT), a gap
  across a hole between periods becomes two ranges, and the counts cover only those slots. A series without an
  entry is neither checked nor reported (one info line names how many); a path resolving to nothing warns naming
  the path and reports no series; an empty inline list counts as not set; an entry with `from >= to` fails naming
  the entry. `expectedCount` stays the slot count of `[from, to)`. Stretches outside every period are not read
  where that saves work: series without a period are not queried, the per-day COUNT spans from the first to the
  last bin a batch's periods touch, and the remaining row reads cover only the union of the batch's periods
  (partly filled bins are read whole). Without validity periods the node reads and reports exactly as before.
- Release note for `DetectStreamDataGaps@1` (AB#9590): the node ships in the package
  `Meshmakers.Octo.Sdk.MeshAdapter` and in the mesh adapter image. The EDA adapter (`octo-adapter-eda`, where the
  energy pipelines run) does not get it with the mesh adapter release: it references that package
  (`$(OctoCommVersion)`, set by its pipeline) and has the node only after its own build against the new package
  version and its own CD, which needs an approval per stage. Pipelines that use the node on an EDA adapter wait for
  that rollout; the user documentation is the node page `DetectStreamDataGaps@1` in the OctoMesh documentation.
- Sample method pipeline `docs/examples/slot-booking-method.yaml`: book a slot with a unique index and answer
  the declared method error `CONCURRENT_CHANGE` (AB#9466). Integration tests `SlotBookingConflictTests` run it
  against MongoDB (Testcontainers).

### Compatibility

- AB#9466 changes no System CK model. A unique index belongs in a CK type's first version: adding one to an
  existing type that holds data is a Major change of the CK model (AB#5347).
