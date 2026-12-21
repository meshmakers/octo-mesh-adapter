using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Configuration;

/// <summary>
///     The SDK's HTTP trigger registers edge defaults for its four seams with <c>TryAdd</c> (site token
///     caller check, log-only audit, no dry run, no error mapping). The mesh adapter must register its own
///     implementations before <c>AddHttpRequestTrigger()</c>; if one registration is lost, the SDK default silently
///     takes its place (for the caller check every route then answers 403) while the trigger tests, which build the
///     trigger with the seams by hand, stay green. This test reads the production registration itself.
/// </summary>
public class HttpTriggerSeamRegistrationTests
{
    public static TheoryData<Type, Type> Seams => new()
    {
        { typeof(IHttpRouteCallerCheck), typeof(IdentityTokenCallerCheck) },
        { typeof(IHttpRouteAudit), typeof(TenantEventHttpRouteAudit) },
        { typeof(IHttpTriggerDryRunEndpoints), typeof(HttpTriggerDryRunEndpoints) },
        { typeof(IHttpRouteErrorMapper), typeof(RuntimeRepositoryHttpRouteErrorMapper) }
    };

    [Theory]
    [MemberData(nameof(Seams))]
    public void AddOctoMeshAdapter_RegistersTheMeshAdapterSeam_AndNoSdkDefault(Type seam, Type meshImplementation)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOctoMeshAdapter();

        var descriptor = Assert.Single(services, d => d.ServiceType == seam);
        Assert.Equal(meshImplementation, descriptor.ImplementationType);
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
    }
}
