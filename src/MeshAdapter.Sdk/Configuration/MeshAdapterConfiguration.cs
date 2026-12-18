namespace Meshmakers.Octo.Sdk.MeshAdapter.Configuration;

/// <summary>
/// Configuration for the mesh adapter.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class MeshAdapterConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MeshAdapterConfiguration"/> class.
    /// </summary>
    public MeshAdapterConfiguration()
    {
        StreamDataHost = "127.0.0.1";
        StreamDataUser = "crate";
    }

    /// <summary>
    /// Internal URI to the reporting service.
    /// </summary>
    public string ReportingServiceUrl { get; set; } = "https://localhost:5007";

    /// <summary>
    ///     Base URL of the AI service's central-key LLM gateway (AB#8691), e.g. <c>https://octo-ai-services:5019</c>;
    ///     <c>AnthropicAiQuery@1</c> with <c>keySource: Central</c> posts to <c>{url}/llm/anthropic/v1/messages</c>.
    ///     Empty by default: a node that asks for the central key then fails before any request (fail closed).
    ///     Environment variable <c>OCTO_ADAPTER__LLMGATEWAYURL</c>.
    /// </summary>
    public string? LlmGatewayUrl { get; set; }

    /// <summary>
    ///     The MCP servers <c>McpToolCall@1</c>, <c>LlmQuery@1</c> and <c>AnthropicAiQuery@1</c> may send a
    ///     service-account or delegated caller token to: base URLs separated by comma,
    ///     semicolon or white space, e.g. the installation's MCP service <c>https://mcp.example.com</c>. An endpoint
    ///     matches an entry with the same scheme, host and port whose path is a prefix of the endpoint's path (whole
    ///     segments). Each entry must be https (plain http only on a loopback address) without user info, query or
    ///     fragment; other entries are ignored. Empty by default: no token is sent to any URL (fail closed):
    ///     <c>McpToolCall@1</c> fails, and the two LLM nodes run without the tools of that server.
    ///     Environment variable <c>OCTO_ADAPTER__MCPSERVERALLOWLIST</c>, chart value <c>mcpServerAllowList</c>, set
    ///     only by the cluster: the communication operator passes its <c>operator.mcpServerAllowList</c> with
    ///     <c>--set</c>, also when empty, so tenant data, an adapter entity's overrides included, cannot extend it.
    ///     Taken only from that environment variable (<see cref="McpServerAllowListFromEnvironment" />); a value
    ///     bound from any other configuration source is replaced.
    /// </summary>
    public string? McpServerAllowList { get; set; }

    /// <summary>
    /// Public URI of the identity service issuing the access tokens accepted by secured trigger nodes.
    /// </summary>
    public string AuthorityUrl { get; set; } = "https://localhost:5003";

    /// <summary>
    /// Additional issuer values accepted on top of <see cref="AuthorityUrl"/>. Needed in
    /// split-horizon setups where the adapter reaches the identity service under a different
    /// host than the token audience does (e.g. an in-cluster adapter fetching discovery via
    /// an internal name while browser tokens carry the public issuer): the issuer claim names
    /// the caller's view, not ours. Discovery and signing keys still come exclusively from
    /// <see cref="AuthorityUrl"/> — entries here widen only the issuer STRING comparison.
    /// </summary>
    public string[] AdditionalValidIssuers { get; set; } = [];

    /// <summary>
    /// License key for IronOCR, consumed by <c>PdfOcrExtraction@1</c>. Supplied at deploy time
    /// (env <c>OCTO_ADAPTER__IRONOCRLICENSEKEY</c>, chart value <c>secrets.ironOcrLicenseKey</c>)
    /// rather than compiled in, the same way the services take their AutoMapper key — a licence
    /// is a secret with an expiry date, and until AB#5449 this one sat in plain text in the node's
    /// source, which meant every rotation was a code change and every clone carried the key.
    /// <para>
    /// 🔴 Deliberately optional and NOT validated at startup. Only one node needs it, most tenants
    /// never run OCR at all, and the whole adapter fleet shares this configuration — a startup
    /// check would take down every adapter in the estate the day the key expires, including the
    /// ones that never call OCR. <c>PdfOcrExtraction@1</c> therefore fails on first use with a
    /// message naming the setting; see <c>MeshAdapterPipelineExecutionException.IronOcrLicenseKeyMissing</c>.
    /// </para>
    /// </summary>
    public string? IronOcrLicenseKey { get; set; }

    /// <summary>
    /// Records an event per invocation of an anonymous trigger route. Off by default because such
    /// a route serves public webhooks, whose volume would dominate a tenant's event log - nothing
    /// prunes it. Opt in per environment with <c>OCTO_ADAPTER__AUDITANONYMOUSINVOCATIONS=true</c>
    /// or <c>--Adapter:AuditAnonymousInvocations=true</c>. Turning it off hides nothing: the
    /// decision always reaches the adapter log at debug level, so raising
    /// <c>OCTO_ADAPTER__MINIMUMLOGLEVEL</c> traces the same traffic, and every invocation is
    /// recorded as a pipeline execution, which unlike the event log has retention.
    /// </summary>
    public bool AuditAnonymousInvocations { get; set; }

    /// <summary>
    /// How a client-credentials token whose <c>tenant_id</c> is not the adapter's tenant is
    /// treated on a secured trigger route (AB#5628). Defaults to
    /// <see cref="ServiceTokenEnforcementMode.Enforce"/>: such a token, and one without a tenant
    /// claim, is refused with <c>403</c>. An environment that still has to inventory its callers can
    /// opt down without a release via <c>OCTO_ADAPTER__SERVICETOKENENFORCEMENT=Warn</c> (or
    /// <c>--Adapter:ServiceTokenEnforcement=Warn</c>); the request then passes but is recorded as a
    /// warning. User tokens are not affected - they are always compared.
    /// </summary>
    public ServiceTokenEnforcementMode ServiceTokenEnforcement { get; set; } = ServiceTokenEnforcementMode.Enforce;

    /// <summary>
    /// Hostname of crate db server
    /// </summary>
    public string StreamDataHost { get; set; }

    /// <summary>
    /// User of crate db
    /// </summary>
    public string StreamDataUser { get; set; }

    /// <summary>
    /// Password for crate db
    /// </summary>
    public string? StreamDataPassword { get; set; }

    /// <summary>
    /// How long a measured archive coverage answer (AB#5157) is served without re-probing CrateDB, in
    /// seconds. The adapter's equivalent of the platform-wide <c>StreamData:Coverage:CacheTtlSeconds</c>
    /// setting — bound onto <c>ArchiveCoverageOptions</c> by
    /// <see cref="ConfigureArchiveCoverageOptions"/>, so the whole adapter configuration keeps living in
    /// the one <c>Adapter</c> section (<c>OCTO_ADAPTER__STREAMDATACOVERAGECACHETTLSECONDS</c>). Zero
    /// disables memoisation and measures on every resolution; a negative value is a misconfiguration and
    /// fails when the cache is created.
    /// </summary>
    public int StreamDataCoverageCacheTtlSeconds { get; set; } = 60;
}