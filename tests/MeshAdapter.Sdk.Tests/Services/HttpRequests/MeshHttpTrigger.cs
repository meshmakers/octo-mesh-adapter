using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MeshAdapter.Sdk.Tests.Services.HttpRequests;

/// <summary>
///     The SDK's HTTP trigger as the central mesh adapter composes it: the SDK route service and
///     <c>FromHttpRequest@2</c> with this adapter's caller check, audit and error mapping. Used by the tests that
///     constructed the adapter's own route service and node before they moved to the SDK.
/// </summary>
internal static class MeshHttpTrigger
{
    /// <summary>The route service with <see cref="IdentityTokenCallerCheck" /> and the tenant event audit.</summary>
    public static HttpRouteService CreateRouteService(IOptions<AdapterOptions> adapterOptions,
        IOptions<MeshAdapterConfiguration> meshAdapterConfiguration, IAdapterEventService eventService) =>
        CreateRouteService(adapterOptions, meshAdapterConfiguration, eventService,
            NullLogger<IdentityTokenCallerCheck>.Instance, NullLogger<HttpRouteService>.Instance);

    /// <summary>The route service with <see cref="IdentityTokenCallerCheck" /> and the tenant event audit.</summary>
    public static HttpRouteService CreateRouteService(IOptions<AdapterOptions> adapterOptions,
        IOptions<MeshAdapterConfiguration> meshAdapterConfiguration, IAdapterEventService eventService,
        ILogger<IdentityTokenCallerCheck> callerCheckLogger, ILogger<HttpRouteService> routeServiceLogger)
    {
        var callerCheck = new IdentityTokenCallerCheck(adapterOptions, meshAdapterConfiguration, eventService,
            callerCheckLogger);
        return new HttpRouteService(adapterOptions, Options.Create(new HttpTriggerOptions()), callerCheck,
            new TenantEventHttpRouteAudit(eventService), routeServiceLogger);
    }

    /// <summary>
    ///     <c>FromHttpRequest@2</c> (internal to the SDK), created the way the pipeline creates it: through the node
    ///     lookup of <c>AddHttpRequestTrigger()</c>, with the services this adapter registers before it.
    /// </summary>
    public static ITriggerPipelineNode CreateFromHttpRequestNode2(IHttpRouteService routeService,
        IAdapterEventService eventService, IHttpTriggerDryRunEndpoints dryRunEndpoints,
        ILoggerProvider? loggerProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (loggerProvider != null)
            {
                logging.SetMinimumLevel(LogLevel.Trace).AddProvider(loggerProvider);
            }
        });
        services.AddSingleton(routeService);
        services.AddSingleton<IHttpRouteAudit>(new TenantEventHttpRouteAudit(eventService));
        services.AddSingleton<IHttpRouteErrorMapper, RuntimeRepositoryHttpRouteErrorMapper>();
        services.AddSingleton(dryRunEndpoints);
        services.AddDataPipeline().AddHttpRequestTrigger();

        var provider = services.BuildServiceProvider();
        var lookup = provider.GetRequiredService<INodeLookupService>();
        if (!lookup.TryGetNodeConfigurationQualifiedName(typeof(FromHttpRequestNodeConfiguration2), out var name)
            || !lookup.TryCreateInstance(provider, name, out var node))
        {
            throw new InvalidOperationException("FromHttpRequest@2 is not registered by AddHttpRequestTrigger().");
        }

        return node;
    }
}
