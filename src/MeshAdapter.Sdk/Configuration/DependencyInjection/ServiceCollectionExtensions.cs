using Meshmakers.Octo.Sdk.MeshAdapter.Services.CrossTenant;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Meshmakers.Octo.MeshAdapter.Nodes.Configuration;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.ExcelImport;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Meshmakers.Octo.Services.Notifications.Services;
using Meshmakers.Octo.Sdk.PostgreSqlNodes;
using Meshmakers.Octo.Sdk.SimulationNodes;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extensions for dependency injection's service collection
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Adds infrastructure components to all octo services
    /// </summary>
    /// <param name="services"></param>
    public static IDataPipelineBuilder AddOctoMeshAdapter(this IServiceCollection services)
    {
        // Attention! Sequence of registration is important
        // First, we register the data pipeline nodes and services, afterward we replace
        // some services with our own implementations

        // The HTTP trigger (FromHttpRequest@2, the route service and its middleware) comes from the SDK. Its caller
        // check, audit, dry run and error mapping are registered here, before AddHttpRequestTrigger() below, so the
        // SDK's defaults for an edge adapter (site token, log-only audit, no dry run) never apply in this adapter.
        services.AddSingleton<IHttpRouteCallerCheck, IdentityTokenCallerCheck>();
        services.AddSingleton<IHttpRouteAudit, TenantEventHttpRouteAudit>();
        services.AddSingleton<IHttpTriggerDryRunEndpoints, HttpTriggerDryRunEndpoints>();
        services.AddSingleton<IHttpRouteErrorMapper, RuntimeRepositoryHttpRouteErrorMapper>();

        var dataPipelineBuilder = services.AddDataPipeline()
            .AddMeshDataPipelineNodes()
            .AddSimulationNodes()
            .AddPostgreSqlNodes()
            .RegisterNode<GetRtEntitiesByWellKnownNameTypeNode>()
            .RegisterNode<GetRtEntitiesByTypeNode>()
            .RegisterNode<WriteVerifiedCallerNode>()
            .RegisterNode<ResolveNotificationChannelNode>()
            .RegisterNode<GetRtEntitiesByIdNode>()
            .RegisterNode<RevealSecretNode>()
            .RegisterNode<CheckDuplicateNode>()
            .RegisterNode<ComputeFileHashNode>()
            .RegisterNode<RenderDataSheetPdfNode>()
            .RegisterNode<RenderHtmlPdfNode>()
            .RegisterNode<MergePdfNode>()
            .RegisterNode<TransformPdfNode>()
            .RegisterNode<BuildSepaCreditTransferNode>()
            .RegisterNode<CreateZipArchiveNode>()
            .RegisterNode<CreateUpdateInfoNode>()
            .RegisterNode<CreateFileSystemItemUpdateNode>()
            .RegisterNode<GetFileSystemContentNode>()
            .RegisterNode<ListMailFoldersNode>()
            .RegisterNode<TestImportConnectionNode>()
            .RegisterNode<ListFailedImportMailsNode>()
            .RegisterNode<RequeueFailedImportMailsNode>()
            .RegisterNode<ApplyChangesNode>()
            .RegisterNode<ApplyChangesNode2>()
            .RegisterNode<FilterLatestUpdateInfoNode>()
            .RegisterNode<BackfillFromRtEntityNode>()
            .RegisterNode<SaveStreamDataInArchiveNode>()
            .RegisterNode<SaveTimeRangeStreamDataInArchiveNode>()
            .RegisterNode<SaveTimeRangeSeriesInArchiveNode>()
            .RegisterNode<UpdateRtEntityIfNewerNode>()
            .RegisterNode<SimulateEnergyMeasurementsNode>()
            .RegisterNode<AllocateCommunityEnergyNode>()
            .RegisterNode<CommunityEnergyBalanceNode>()
            .RegisterNode<PrepareMeterReadingsNode>()
            .RegisterNode<RegisterSelfReportedMeteringPointNode>()
            .RegisterNode<SimulateEnergyMeasurementsV2Node>()
            .RegisterNode<GetOrCreateRtEntitiesByTypeNode>()
            .RegisterNode<GetAssociationTargetsNode>()
            .RegisterNode<DataMappingNode>()
            .RegisterNode<ImportFromCsvNode>()
            .RegisterNode<ImportFromExcelNode>()
            .RegisterNode<ImportFromCamt053Node>()
            .RegisterNode<CreateAssociationUpdateNode>()
            .RegisterNode<GetNotificationTemplateNode>()
            .RegisterNode<PrepareNotificationNode>()
            .RegisterNode<CommitNotificationStateNode>()
            .RegisterNode<PlaceholderReplaceNode>()
            .RegisterNode<ResolveNotificationPlaceholdersNode>()
            .RegisterNode<EMailSenderNode>()
            .RegisterNode<EMailSenderNode2>()
            .RegisterNode<SftpUploadNode>()
            .RegisterNode<SftpDeleteNode>()
            .RegisterNode<ToDiscordNode>()
            .RegisterNode<SignalSenderNode>()
            .RegisterNode<GetQueryByIdNode>()
            .RegisterNode<GetStreamDataNode>()
            .RegisterNode<SftpListNode>()
            .RegisterNode<SftpDownloadNode>()
            .RegisterNode<AggregateStreamDataNode>()
            .RegisterNode<DetectStreamDataGapsNode>()
            .RegisterNode<GetPipelineConfigByCkTypeIdNode>()
            .RegisterNode<GetNumberRangeGapReportNode>()
            .RegisterNode<QueryResultToMarkdownTableNode>()
            .RegisterNode<MakeHttpRequestNode>()
            .RegisterNode<VerifyCaptchaNode>()
            .RegisterNode<RenderDelimitedTextNode>()
            .RegisterNode<ConvertToCsvNode>()
            .RegisterNode<GenerateAndStoreReportNode>()
            .RegisterNode<PdfOcrExtractionNode>()
            .RegisterNode<AnthropicAiQueryNode>()
            .RegisterNode<LlmQueryNode>()
            .RegisterNode<McpToolCallNode>()
            .RegisterNode<StatisticalAnomalyNode>()
            .RegisterNode<MachineLearningAnomalyNode>()
            .RegisterNode<ReplyToTeamsChannelNode>()
            .RegisterNode<TeamsBotReplyNode>()
            .RegisterNode<SendMicrosoftGraphEmailNode>()
            .RegisterNode<MinMaxNode>()
            .RegisterNode<ApplyDataPointMappingsNode>()
            .RegisterNode<BuildMappingTargetsNode>()
            .RegisterNode<GenerateDataPointMappingsNode>()
            .RegisterNode<ExportDataPointMappingsNode>()
            .RegisterNode<ImportDataPointMappingsNode>()
            .RegisterNode<ValidateDataPointCoverageNode>()
            .RegisterNode<DeployPipelineNode>()
            .RegisterNode<MapToRecordArrayNode>()
            .RegisterNode<UpdateRecordArrayItemNode>()
            .RegisterNode<UpdateRecordArrayItemV2Node>()
            .RegisterNode<GrafanaProvisionTenantNode>()
            .RegisterNode<GrafanaDeprovisionTenantNode>()
            .RegisterTriggerNode<FromEmailNode>()
            .RegisterTriggerNode<FromMicrosoftGraphNode>()
            .RegisterTriggerNode<FromMicrosoftGraphEmailNode>()
            .RegisterTriggerNode<FromHttpRequestNode>()
            .AddHttpRequestTrigger()
            .RegisterTriggerNode<FromPipelineTriggerEventNode>()
            .RegisterTriggerNode<FromNotificationScheduleNode>()
            .RegisterTriggerNode<FromSendNotificationNode>()
            .RegisterTriggerNode<FromWatchRtEntityNode>()
            .RegisterTriggerNode<FromTeamsBotNode>()
            .RegisterTriggerNode<FromSignalNode>()
            .RegisterEtlContext<IMeshEtlContext>();

        services.AddSingleton<IServiceAccountTokenService, ServiceAccountTokenService>();
        // Cross-tenant access within a tenant subtree: the registry (relation), the identity proof and the guard that
        // combines them. TryAdd, so a host can wire another identity provider.
        services.TryAddSingleton<ITenantRegistryReader, TenantRegistryReader>();
        services.TryAddSingleton<ICrossTenantIdentityProvider, IdentityServiceCrossTenantIdentityProvider>();
        services.TryAddSingleton<ICrossTenantAccessGuard, CrossTenantAccessGuard>();
        // AB#5538: configurations copied into the data context register their Secret values by CK type.
        services.Replace(ServiceDescriptor
            .Singleton<IConfigurationSecretAttributeResolver, CkConfigurationSecretAttributeResolver>());

        // AB#5126 caller-binding seam. The binder enforces the per-trigger three-state policy for
        // every channel trigger and consumes a single IVerifiedCallerDirectory. That directory is now
        // a COMPOSITE (AB#5123) that dispatches a sender by its kind to per-kind leaf directories
        // (IKindVerifiedCallerDirectory), so the channels coexist:
        //   • EntraID (AB#5124): resolves a Teams sender's AAD object id to the IdP-provisioned user.
        //   • Phone  (AB#5123): resolves a Signal sender's number to the self-service-enrolled user.
        //   • E-mail (AB#5125): resolves an inbound mail's From to the admin-whitelisted user; its
        //     message trust is the DKIM/DMARC verdict the e-mail trigger derived.
        // All read the AB#5122 verified-identifier directory through generic CK access over the
        // tenant repository, and all stay fail-closed for kinds they do not own. A new channel adds
        // one leaf and one registration line with no change to the binder or the composite.
        services.AddSingleton<IEntraIdUserLookup, CkEntraIdUserLookup>();
        services.AddSingleton<IPhoneUserLookup, CkPhoneUserLookup>();
        services.AddSingleton<IEmailUserLookup, CkEmailUserLookup>();
        // Reverse direction (AB#5152): subjectId → verified channel identifiers + preference, for
        // ResolveNotificationChannel@1's system-initiated-message routing.
        services.AddSingleton<ISubjectChannelLookup, CkSubjectChannelLookup>();
        services.AddSingleton<IKindVerifiedCallerDirectory, EntraIdVerifiedCallerDirectory>();
        services.AddSingleton<IKindVerifiedCallerDirectory, PhoneVerifiedCallerDirectory>();
        services.AddSingleton<IKindVerifiedCallerDirectory, EmailVerifiedCallerDirectory>();
        services.AddSingleton<IVerifiedCallerDirectory, CompositeVerifiedCallerDirectory>();
        services.AddSingleton<IChannelCallerBinder, ChannelCallerBinder>();

        // Shared by every SFTP node. Stateless: the per-server concurrency counters live on
        // the ETL context, so a redeployed pipeline picks up a changed limit.
        services.AddSingleton<ISftpSessionFactory, SshNetSftpSessionFactory>();

        // Register CommunicationServicesClient for DeployDataFlow node
        services.AddOptions<CommunicationServiceClientOptions>()
            .Configure<IOptions<AdapterOptions>>((options, adapterOptions) =>
            {
                options.EndpointUri = adapterOptions.Value.CommunicationControllerServicesUri;
                // AB#4924: the DeployDataFlow/DeployPipeline node's client talks to the
                // controller as THIS adapter, on its own tenant route — process-level, not
                // execution-level.
                options.TenantId = adapterOptions.Value.DedicatedTenantId;
            });
        services.AddSingleton<ICommunicationServicesClient, CommunicationServicesClient>();
        // AB#8699: DeployPipeline@1 calls the controller as its service account with a client of its own,
        // so the account's token never enters the process-wide holder below.
        services.AddSingleton<IServiceAccountCommunicationClientFactory, ServiceAccountCommunicationClientFactory>();
        // AB#9563: with Adapter:AssetRepositoryServicesUri set, DeployPipeline@1 deploys through the CK method
        // Pipeline.Deploy-1 instead (per adapter, no global flag); one INFO line at startup names the path.
        services.AddSingleton<IServiceAccountPipelineDeployMethodFactory, ServiceAccountPipelineDeployMethodFactory>();
        services.AddHostedService<PipelineDeployPathStartupLog>();
        services.AddSingleton<ICommunicationServiceClientAccessToken>(provider =>
            (ICommunicationServiceClientAccessToken)provider.GetRequiredService<IServiceClientAccessToken>());
        services.AddCkModelSystemNotificationV2();

        // Only the event repository is taken from the notification package; AddOctoNotification()
        // would also install a blueprint bootstrap, the notification and markdown services and
        // replace the runtime engine's audit sink, none of which an adapter needs.
        services.AddScoped<IEventRepository, EventRepository>();
        services.AddSingleton<IAdapterEventService, AdapterEventService>();

        // AB#5157: the coverage memo the resolution-aware archive selection reads is built from these
        // options when the stream-data registration below resolves it, so the TTL is configurable from
        // the adapter's own section instead of being fixed at the engine default.
        services.AddSingleton<IConfigureOptions<ArchiveCoverageOptions>, ConfigureArchiveCoverageOptions>();

        services.AddRuntimeEngine()
            .AddMongoDbRuntimeRepository()
            .AddCrateDbStreamDataRepository<ConfigureStreamDataConfiguration>()
            .AddRuntimeReadGuard();

        // AB#9824: pipeline nodes read runtime entities directly through the engine, past the asset repository's
        // query guard. The read guard logs one warning per execution and node and counts
        // octo.engine.runtime_read.unbounded for every read without take or with take above
        // RuntimeReadGuard:MaxTake (helm runtimeReadGuard.mode / maxTake). It never changes a read. AB#8911: it also
        // registers RuntimeReadCapPolicy (DefaultTake, MaxResultTake, Enforce; unset by default), which RtReadPaging asks.
        // Bound from the host's IConfiguration when it has one (every service host does; a bare test container does
        // not, and BindConfiguration would then fail every resolve of the guard and with it the tenant context). An
        // unbindable value surfaces in the guard as one warning (event 41002) and the guard runs as Warn.
        services.AddOptions<RuntimeReadGuardOptions>().Configure<IServiceProvider>((options, provider) =>
            provider.GetService<IConfiguration>()?.GetSection(RuntimeReadGuardOptions.SectionName).Bind(options));

        // AB#10354: GetRtEntitiesByType@1, GetRtEntitiesByWellKnownName@1, GetQueryById@1 (simple queries) and
        // GetAssociationTargets@1 read in pages of at most RuntimeReadGuard:MaxTake when their take is missing or larger,
        // so every read they send stays below the guard's limit.
        services.AddSingleton<RtReadPaging>();
        // The read guard section is validated when the adapter starts (41002 at startup, not at the first read).
        services.AddHostedService<RuntimeReadGuardStartupValidation>();

        services.AddOctoServiceInfrastructure();

        // AB#5538: Secret markers in the data context reflect the key ring (keyMissing for an unknown
        // key id) - one registration for every entity-reading node, see PipelineSecretMarkerRegistration.
        services.AddHostedService<PipelineSecretMarkerRegistration>();

        services.AddSingleton<IContextCreatorService, MeshContextCreatorService>();
        services.AddScoped<IWellKnownNameLoader, WellKnownNameLoader>();

        // AB#4920: eager CK-model warm-up so the first pipeline execution after a wake from
        // 0 replicas (on-demand lifecycle, AB#4914) does not pay the model load. Triggered by
        // MeshAdapterService.StartupAsync after the configuration was applied — deliberately
        // not a hosted service, because at process start the system context is not configured
        // yet. Background-only, opt-out via AdapterOptions.EagerCkModelLoad.
        services.AddSingleton<ICkModelWarmupService, CkModelWarmupService>();

        // We want to ensure that all mesh adapters are using the same security configuration.
        // Whether the scheme is actually usable cannot be decided here - MeshAdapterConfiguration
        // is bound later - so the decision lives in ConfigureJwtBearerOptions, which leaves
        // JwtBearerOptions.Authority unset when no identity service is configured, and in
        // UseOctoMeshAdapter, which then skips the authentication middleware.
        services.AddCors();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();

        // the MakeHttpRequestNode requires an HttpClient to make requests
        services.AddHttpClient();
        services.AddHttpClient("Discord");
        services.AddHttpClient("Signal");
        services.AddHttpClient(VerifyCaptchaNode.HttpClientName).RemoveAllLoggers();

        services.AddMcpHttpClient();

        services.AddLlmProviderHttpClient();

        services.AddSingleton<IPostConfigureOptions<MeshAdapterConfiguration>, McpServerAllowListFromEnvironment>();

        return dataPipelineBuilder;
    }

    /// <summary>
    ///     The HTTP client of every MCP call (<c>McpToolCall@1</c>, <c>LlmQuery@1</c>, <c>AnthropicAiQuery@1</c>).
    ///     Some tool calls (e.g. tree queries) take a while, hence 5 minutes.
    ///     Redirects are not followed: the MCP server allow-list checks the configured URL only, and a 307 repeats
    ///     the tool arguments and the session id at whatever host it names.
    /// </summary>
    internal static IServiceCollection AddMcpHttpClient(this IServiceCollection services)
    {
        services.AddHttpClient(McpToolClient.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(5))
            .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false);
        return services;
    }

    /// <summary>
    ///     The HTTP client of the LLM providers (<c>AnthropicAiQuery@1</c>, <c>LlmQuery@1</c>). Long-running
    ///     tool-use loops with several MCP tool rounds exceed the default 100 s timeout, hence 10 minutes.
    ///     Redirects are not followed: a handler that follows them sends the request and its data to whatever
    ///     origin a redirect names, and with it the custom header <c>x-api-key</c> (Anthropic; .NET drops
    ///     <c>Authorization</c> on a redirect to another origin, not custom headers). No cookies are kept: the factory pools
    ///     handlers, so a cookie one configured endpoint sets would otherwise go to another endpoint on that host.
    /// </summary>
    internal static IServiceCollection AddLlmProviderHttpClient(this IServiceCollection services)
    {
        services.AddHttpClient(AnthropicMessagesChatClient.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(10))
            .UseSocketsHttpHandler((handler, _) =>
            {
                handler.AllowAutoRedirect = false;
                // Pooled handlers share their cookie container: a cookie one endpoint sets must not reach another.
                handler.UseCookies = false;
            });
        return services;
    }
}