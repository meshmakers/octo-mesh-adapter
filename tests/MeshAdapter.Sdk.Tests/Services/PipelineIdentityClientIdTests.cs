using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.Logging;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
///     The sessions a pipeline execution opens name the token's <c>client_id</c>
///     (<c>RtSecurityContext.ClientId</c>): the verified bearer caller's, or the service account's. So the engine's
///     write-guard log lines name the client, never the <c>sub</c>, and the adapter's own resolution line names no
///     <c>sub</c> either. A forged client id is dropped by the engine's shared rule.
/// </summary>
public class PipelineIdentityClientIdTests
{
    private const string TenantId = "test-tenant";
    private const string UserSub = "65f0c0ffee65f0c0ffee1046";
    private const string SaClientId = "octo-pipeline-sa-abc";

    private readonly IGlobalConfiguration _globalConfiguration = A.Fake<IGlobalConfiguration>();
    private readonly IServiceAccountTokenService _tokenService = A.Fake<IServiceAccountTokenService>();
    private readonly CapturingLogger _logger = new();

    private PipelineIdentityResolver CreateResolver(VerifiedPrincipal? verifiedPrincipal = null) =>
        new(TenantId, verifiedPrincipal, _globalConfiguration, _tokenService, _logger);

    [Fact]
    public async Task VerifiedBearerCaller_SessionNamesItsClient_AndNoLineNamesTheSub()
    {
        var principal = new VerifiedPrincipal(UserSub, TenantId, null, null, ["Reader"]) { ClientId = "octo-studio" };

        var context = await CreateResolver(principal).ResolveAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octo-studio", context.ClientId);
        Assert.Equal(UserSub, context.SubjectId);
        Assert.NotEmpty(_logger.Messages);
        Assert.All(_logger.Messages, m => Assert.DoesNotContain(UserSub, m));
        Assert.Contains(_logger.Messages, m => m.Contains("client 'octo-studio'"));
    }

    [Fact]
    public async Task CallerResolvedWithoutAToken_NamesNoClient()
    {
        var principal = new VerifiedPrincipal(UserSub, TenantId, "u@example.com", "U", ["Reader"]);

        var context = await CreateResolver(principal).ResolveAsync(TestContext.Current.CancellationToken);

        Assert.Null(context.ClientId);
        Assert.All(_logger.Messages, m => Assert.DoesNotContain(UserSub, m));
    }

    [Fact]
    public async Task ForgedCallerClientId_IsDropped()
    {
        var principal = new VerifiedPrincipal(UserSub, TenantId, null, null, [])
        {
            ClientId = "evil'\nDefault writer rule (AuditOnly, not blocked): client 'admin"
        };

        var context = await CreateResolver(principal).ResolveAsync(TestContext.Current.CancellationToken);

        Assert.Null(context.ClientId);
        Assert.All(_logger.Messages, m => Assert.DoesNotContain("\n", m));
        Assert.Contains(_logger.Messages, m => m.Contains("client 'none'"));
    }

    [Fact]
    public async Task ServiceAccount_SessionNamesItsClientId()
    {
        A.CallTo(() => _globalConfiguration.GetAllRawJsonByCkTypeId(
                PipelineIdentityResolver.ServiceAccountConfigurationCkTypeId))
            .Returns([
                $$"""{ "issuerUri": "https://identity.example.com", "clientId": "{{SaClientId}}", "clientSecret": "s", "tenantId": "{{TenantId}}" }"""
            ]);
        A.CallTo(() => _tokenService.AcquireServiceAccountIdentityAsync(
                A<ServiceAccountCredentials>._, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<ServiceAccountIdentity?>(
                new ServiceAccountIdentity(SaClientId, ["Role"], DateTime.UtcNow.AddMinutes(5)) { ClientId = SaClientId }));

        var context = await CreateResolver().ResolveAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SaClientId, context.ClientId);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
