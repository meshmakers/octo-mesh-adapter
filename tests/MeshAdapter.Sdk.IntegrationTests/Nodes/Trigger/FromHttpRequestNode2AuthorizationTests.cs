using Meshmakers.Octo.ConstructionKit.Contracts;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FakeItEasy;
using Duende.IdentityModel;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;
using HttpMethod = Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers.HttpMethod;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Trigger;

/// <summary>
/// Drives real HTTP requests through the adapter's own middleware chain
/// (<c>UseOctoMeshAdapter</c>) so the JWT bearer wiring, the production
/// <see cref="ConfigureJwtBearerOptions"/> and the route gate are exercised together. Unit
/// tests inject a ready-made <c>ClaimsPrincipal</c>; only here does a token get signed,
/// transmitted in a header and validated, which is what covers expiry.
/// </summary>
public sealed class FromHttpRequestNode2AuthorizationTests : IDisposable
{
    private const string TenantId = "testTenant";
    private const string Authority = "https://identity.test.local";
    private const string Route = "/webhook";

    private readonly RsaSecurityKey _signingKey = new(RSA.Create(2048)) { KeyId = "test-key" };
    private readonly ITriggerContext _triggerContext = A.Fake<ITriggerContext>();
    private readonly RecordingEventService _eventService = new();
    private IHost? _host;
    private string? _authenticationFailure;

    /// <summary>Captures the audit trail a decision writes, without touching the event store.</summary>
    private sealed class RecordingEventService : IAdapterEventService
    {
        public List<(RtEventLevelsEnum Level, string Message)> Events { get; } = [];

        public Task StoreDebugEventAsync(string? tenantId, string message)
        {
            Events.Add((RtEventLevelsEnum.Debug, message));
            return Task.CompletedTask;
        }

        public Task StoreInformationEventAsync(string? tenantId, string message)
        {
            Events.Add((RtEventLevelsEnum.Information, message));
            return Task.CompletedTask;
        }

        public Task StoreWarningEventAsync(string? tenantId, string message, RtEntityId? associatedRtEntityId = null)
        {
            Events.Add((RtEventLevelsEnum.Warning, message));
            return Task.CompletedTask;
        }

    }

    public void Dispose()
    {
        _host?.Dispose();
    }

    [Fact]
    public async Task RequestWithoutAuthorizationHeader_IsRejectedUnauthorized()
    {
        using var client = await CreateClientAsync();

        var response = await client.PostAsJsonAsync($"/{TenantId}{Route}", new { probe = 1 }, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // RFC 6750 §3.1: a request that carried no credentials gets a bare challenge - there is
        // no token to describe, and an error code here would be describing nothing.
        Challenge(response).Should().Be("Bearer");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task RequestWithExpiredToken_IsRejectedUnauthorized()
    {
        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, expires: DateTime.UtcNow.AddMinutes(-30), roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // The one code a client may act on: a refreshed token carries a later expiry.
        Challenge(response).Should().Contain("error=\"invalid_token\"")
            .And.Contain("error_code=\"token_expired\"");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task RequestWithTokenSignedByAnotherKey_IsRejectedUnauthorized()
    {
        using var client = await CreateClientAsync();
        using var foreignRsa = RSA.Create(2048);
        var foreignKey = new RsaSecurityKey(foreignRsa) { KeyId = "test-key" };
        var token = CreateToken(TenantId, roles: "TenantAdmin", signingKey: foreignKey);

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Challenge(response).Should().Contain("error_code=\"signature_invalid\"");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task RequestWithATokenFromAnotherAuthority_NamesTheIssuer()
    {
        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, roles: "TenantAdmin", issuer: "https://identity.other.local/");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // The misconfigured-AUTHORITYURL case: a refresh yields a token with the same issuer,
        // so a client that keeps refreshing here spends a grant per user action forever.
        Challenge(response).Should().Contain("error_code=\"issuer_invalid\"");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task RequestWithATokenForAnotherAudience_NamesTheAudience()
    {
        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, roles: "TenantAdmin", audience: "someOtherApi");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Challenge(response).Should().Contain("error_code=\"audience_invalid\"");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task ADeniedRequest_ExposesTheChallengeToBrowserClients()
    {
        using var client = await CreateClientAsync();

        var response = await client.PostAsJsonAsync($"/{TenantId}{Route}", new { probe = 1 }, TestContext.Current.CancellationToken);

        // Without this the challenge travels the wire but no script may read it, which would
        // leave every browser caller exactly as blind as before the change.
        response.Headers.GetValues("Access-Control-Expose-Headers")
            .Should().ContainSingle().Which.Should().Contain("WWW-Authenticate");
    }

    [Fact]
    public async Task RequestWithoutTheRequiredRole_IsRejectedForbidden()
    {
        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, roles: "Reader");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // Naming the roles saves the caller from guessing which of the two 403 causes it hit.
        Challenge(response).Should().Contain("error=\"insufficient_scope\"")
            .And.Contain("error_code=\"role_missing\"")
            .And.Contain("required_roles=\"TenantAdmin\"");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task RequestWithATokenOfAnotherTenant_IsRejectedForbidden()
    {
        using var client = await CreateClientAsync();
        var token = CreateToken("otherTenant", roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Challenge(response).Should().Contain("error_code=\"tenant_mismatch\"");
        PipelineExecutions().Should().Be(0);
    }

    /// <remarks>
    /// AB#5628: a client-credentials client of another tenant holding a role whose name the route
    /// requires must not reach it. identity stamps tenant_id on every such token since AB#5032.
    /// </remarks>
    [Fact]
    public async Task RequestWithAServiceTokenOfAnotherTenant_IsRejectedForbiddenAndAudited()
    {
        using var client = await CreateClientAsync();
        var token = CreateServiceToken("otherTenant", roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, _authenticationFailure ?? "no failure recorded");
        Challenge(response).Should().Contain("error_code=\"tenant_mismatch\"");
        PipelineExecutions().Should().Be(0);
        _eventService.Events.Should().ContainSingle(e => e.Level == RtEventLevelsEnum.Warning &&
                                                         e.Message.Contains("Denied") &&
                                                         e.Message.Contains("client machine-client") &&
                                                         e.Message.Contains("'otherTenant'"));
    }

    [Fact]
    public async Task RequestWithAServiceTokenWithoutTenant_IsRejectedForbidden()
    {
        using var client = await CreateClientAsync();
        var token = CreateServiceToken(null, roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, _authenticationFailure ?? "no failure recorded");
        Challenge(response).Should().Contain("error_code=\"tenant_mismatch\"");
        PipelineExecutions().Should().Be(0);
    }

    [Fact]
    public async Task RequestWithAServiceTokenOfTheOwnTenant_TriggersThePipeline()
    {
        using var client = await CreateClientAsync();
        var token = CreateServiceToken(TenantId, roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK, _authenticationFailure ?? "no failure recorded");
        PipelineExecutions().Should().Be(1);
    }

    [Fact]
    public async Task RequestWithAServiceTokenOfAnotherTenant_InWarnMode_PassesButIsAudited()
    {
        using var client = await CreateClientAsync(ServiceTokenEnforcementMode.Warn);
        var token = CreateServiceToken("otherTenant", roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK, _authenticationFailure ?? "no failure recorded");
        PipelineExecutions().Should().Be(1);
        _eventService.Events.Should().Contain(e => e.Level == RtEventLevelsEnum.Warning &&
                                                   e.Message.Contains("would be denied") &&
                                                   e.Message.Contains("client machine-client"));
        _eventService.Events.Should().OnlyContain(e => !e.Message.Contains("Bearer"));
    }

    [Fact]
    public async Task RequestWithTheRequiredRole_TriggersThePipeline()
    {
        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, roles: "TenantAdmin");

        var response = await Post(client, token);

        response.StatusCode.Should().Be(HttpStatusCode.OK, _authenticationFailure ?? "no failure recorded");
        PipelineExecutions().Should().Be(1);
    }

    [Fact]
    public async Task EveryDecisionOnASecuredRoute_IsAudited()
    {
        using var client = await CreateClientAsync();

        await client.PostAsJsonAsync($"/{TenantId}{Route}", new { probe = 1 }, TestContext.Current.CancellationToken);
        await Post(client, CreateToken(TenantId, roles: "Reader"));
        await Post(client, CreateToken(TenantId, roles: "TenantAdmin"));

        _eventService.Events.Should().HaveCount(3);
        _eventService.Events[0].Should().Match<(RtEventLevelsEnum Level, string Message)>(
            e => e.Level == RtEventLevelsEnum.Warning && e.Message.Contains("no valid access token"));
        _eventService.Events[1].Should().Match<(RtEventLevelsEnum Level, string Message)>(
            e => e.Level == RtEventLevelsEnum.Warning && e.Message.Contains("none of the required roles"));
        _eventService.Events[2].Should().Match<(RtEventLevelsEnum Level, string Message)>(
            e => e.Level == RtEventLevelsEnum.Information && e.Message.Contains("Allowed"));
        _eventService.Events.Should().OnlyContain(e => !e.Message.Contains("Bearer"));
    }

    [Fact]
    public async Task SecuredRoute_DoesNotHandTheTokenToThePipeline()
    {
        JsonNode? receivedInput = null;
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes((ExecutePipelineOptions _, object? input) => receivedInput = input as JsonNode)
            .Returns(Task.FromResult<object?>(null));

        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, roles: "TenantAdmin");

        await Post(client, token);

        receivedInput.Should().NotBeNull();
        receivedInput!["headers"]?["Authorization"].Should().BeNull();
    }

    /// <remarks>
    /// AB#5674: a pipeline that does not shape its result (no <c>Project@1 clear</c>) ends with the
    /// request still in its data root. Over a real HTTP round trip with a valid token the caller must
    /// get the pipeline's own result and none of the request it sent.
    /// </remarks>
    [Fact]
    public async Task UnshapedPipeline_ResponseCarriesNoRequestHeadersPrincipalOrBody()
    {
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .ReturnsLazily((ExecutePipelineOptions _, object? input) =>
            {
                var root = ((JsonNode)input!).DeepClone().AsObject();
                root["result"] = "done";
                return Task.FromResult<object?>(root);
            });

        using var client = await CreateClientAsync();
        var token = CreateToken(TenantId, roles: "TenantAdmin");
        var request = new HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/{TenantId}{Route}?q=query-marker-5674")
        {
            Content = JsonContent.Create(new { probe = "body-marker-5674" })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Custom", "header-marker-5674");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK, _authenticationFailure ?? "no failure recorded");
        var body = JsonNode.Parse(text)!.AsObject();
        body["result"]!.GetValue<string>().Should().Be("done");
        foreach (var key in new[]
                 {
                     "path", "method", "principal", "headers", "body", "bodyEncoding", "query", "files", "formData",
                     "contentType", "contentLength"
                 })
        {
            body.ContainsKey(key).Should().BeFalse($"'{key}' belongs to the request, not the response");
        }

        text.Should().NotContain("header-marker-5674").And.NotContain("body-marker-5674")
            .And.NotContain("query-marker-5674").And.NotContain("660000000000000000000042")
            .And.NotContain("TenantAdmin").And.NotContain(token);
    }

    private Task<HttpResponseMessage> Post(HttpClient client, string token)
    {
        var request = new HttpRequestMessage(System.Net.Http.HttpMethod.Post, $"/{TenantId}{Route}")
        {
            Content = JsonContent.Create(new { probe = 1 })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client.SendAsync(request);
    }

    private int PipelineExecutions()
    {
        return Fake.GetCalls(_triggerContext)
            .Count(call => call.Method.Name == nameof(ITriggerContext.ExecuteAsync));
    }

    /// <summary>
    /// Builds the adapter's HTTP host with one secured route requiring the TenantAdmin role.
    /// Everything about token validation comes from production configuration; only the signing
    /// keys are supplied statically, so no OpenID discovery document has to be fetched.
    /// </summary>
    private async Task<HttpClient> CreateClientAsync(
        ServiceTokenEnforcementMode serviceTokenEnforcement = ServiceTokenEnforcementMode.Enforce)
    {
        var nodeContext = A.Fake<INodeContext>();
        A.CallTo(() => nodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration2>())
            .Returns(new FromHttpRequestNodeConfiguration2
            {
                Path = Route, Method = HttpMethod.Post, RequiredRoles = ["TenantAdmin"]
            });
        A.CallTo(() => _triggerContext.NodeContext).Returns(nodeContext);

        _host = await new HostBuilder()
            .ConfigureWebHost(webHost => webHost
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.Configure<AdapterOptions>(options => options.DedicatedTenantId = TenantId);
                    services.Configure<MeshAdapterConfiguration>(options =>
                    {
                        options.AuthorityUrl = Authority;
                        options.ServiceTokenEnforcement = serviceTokenEnforcement;
                    });
                    services.AddCors();
                    services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
                    services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();
                    services.AddSingleton<IAdapterEventService>(_eventService);
                    // The SDK route service with the caller check and audit the mesh adapter plugs in.
                    services.AddSingleton<IHttpRouteCallerCheck, IdentityTokenCallerCheck>();
                    services.AddSingleton<IHttpRouteAudit, TenantEventHttpRouteAudit>();
                    services.AddSingleton<IHttpRouteService, HttpRouteService>();
                    services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    {
                        // Authority makes the handler build a ConfigurationManager that would fetch
                        // the discovery document over the network, so it is replaced by a static one
                        // holding the test signing key. Issuer, audience and lifetime handling stay
                        // exactly as production configured them.
                        var configuration = new OpenIdConnectConfiguration { Issuer = $"{Authority}/" };
                        configuration.SigningKeys.Add(_signingKey);
                        options.ConfigurationManager =
                            new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                        options.Events = new JwtBearerEvents
                        {
                            OnAuthenticationFailed = ctx =>
                            {
                                _authenticationFailure = ctx.Exception.ToString();
                                return Task.CompletedTask;
                            }
                        };
                    });
                })
                .Configure(app =>
                {
                    app.UseOctoMeshAdapter();

                    var node = CreateFromHttpRequestNode2(
                        app.ApplicationServices.GetRequiredService<IHttpRouteService>(), _eventService,
                        A.Fake<IHttpTriggerDryRunEndpoints>());
                    node.StartAsync(_triggerContext).GetAwaiter().GetResult();
                }))
            .StartAsync();

        return _host.GetTestClient();
    }

    /// <summary>The challenge as one string, the way a client reads it off the response.</summary>
    private static string Challenge(HttpResponseMessage response)
    {
        return response.Headers.WwwAuthenticate.ToString();
    }

    /// <summary>
    /// A client-credentials token as identity issues it since AB#5032: no subject, a client id and
    /// - unless <paramref name="tenantId"/> is null - the tenant it was requested for.
    /// </summary>
    private string CreateServiceToken(string? tenantId, string? roles = null)
    {
        var issuedAt = DateTime.UtcNow.AddMinutes(-5);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = $"{Authority}/",
            Audience = CommonConstants.OctoApi,
            IssuedAt = issuedAt,
            NotBefore = issuedAt,
            Expires = issuedAt.AddHours(1),
            SigningCredentials = new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object> { ["client_id"] = "machine-client" }
        };

        if (tenantId != null)
        {
            descriptor.Claims["tenant_id"] = tenantId;
        }

        if (roles != null)
        {
            descriptor.Claims[JwtClaimTypes.Role] = roles;
        }

        return new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor);
    }

    private string CreateToken(string tenantId, DateTime? expires = null, string? roles = null,
        SecurityKey? signingKey = null, string? issuer = null, string? audience = null)
    {
        // An expired token has to have been issued before it expired, so the issue time is
        // derived from the expiry rather than from now.
        var expiry = expires ?? DateTime.UtcNow.AddMinutes(30);
        var issuedAt = expiry.AddHours(-1);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? $"{Authority}/",
            Audience = audience ?? CommonConstants.OctoApi,
            IssuedAt = issuedAt,
            NotBefore = issuedAt,
            Expires = expiry,
            SigningCredentials = new SigningCredentials(signingKey ?? _signingKey,
                SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                [JwtClaimTypes.Subject] = "660000000000000000000042",
                ["tenant_id"] = tenantId
            }
        };

        if (roles != null)
        {
            descriptor.Claims[JwtClaimTypes.Role] = roles;
        }

        return new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor);
    }

    /// <summary>
    ///     <c>FromHttpRequest@2</c> (internal to the SDK), created the way the pipeline creates it: through the node
    ///     lookup of <c>AddHttpRequestTrigger()</c>, with the route service of the host and the audit, error mapping
    ///     and dry run the mesh adapter plugs in.
    /// </summary>
    private static ITriggerPipelineNode CreateFromHttpRequestNode2(IHttpRouteService routeService,
        IAdapterEventService eventService, IHttpTriggerDryRunEndpoints dryRunEndpoints)
    {
        var services = new ServiceCollection();
        services.AddLogging();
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
