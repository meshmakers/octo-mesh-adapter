using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshAdapter.Sdk.Tests.Services;

/// <summary>
/// Covers <see cref="ServiceAccountTokenService.AcquireDelegatedTokenAsync" /> — the OctoMesh
/// on-behalf-of grant the AI prompt path uses to reach the MCP server as the END USER instead of as
/// a service account with full <c>octo_api</c> reach (AB#5026 / AB#5031).
///
/// The load-bearing assertion is the last one: the delegated token must be RETURNED and must never
/// be written into <see cref="IServiceClientAccessToken" />. That instance is a process-wide
/// singleton and doubles as the adapter's own service identity towards the communication controller,
/// so a user-bound token stored there would leak one caller's identity into every concurrent request.
/// </summary>
public class ServiceAccountTokenServiceTests
{
    private const string Issuer = "https://identity.example.com";
    private const string TokenEndpoint = Issuer + "/connect/token";
    private const string WellKnownName = "ServiceAccountConfig";
    private const string ClientId = "accounting-ai-prompt";
    private const string ClientSecret = "s3cr3t";
    private const string TenantId = "testTenant";
    private const string SubjectToken = "ey.the.callers.token";

    private static readonly RtCkId<CkTypeId> ServiceAccountType =
        new("System.Communication/ServiceAccountConfiguration");

    private readonly ITenantRepository _tenantRepository = A.Fake<ITenantRepository>();

    public ServiceAccountTokenServiceTests()
    {
        A.CallTo(() => _tenantRepository.GetSessionAsync()).Returns(Task.FromResult(A.Fake<IOctoSession>()));
        SetupConfiguration(tenantId: TenantId);
    }

    private void SetupConfiguration(string? tenantId, string? clientId = ClientId, string? issuer = Issuer,
        string? secret = ClientSecret)
    {
        SetupConfigurationWithSecretValue(tenantId, secret, clientId, issuer);
    }

    /// <summary>AB#5538: the secret slot may hold an RtSecretValue once ClientSecret is a Secret.</summary>
    private void SetupConfigurationWithSecretValue(string? tenantId, object? secret, string? clientId = ClientId,
        string? issuer = Issuer)
    {
        var entity = new RtEntity(ServiceAccountType, new OctoObjectId("670000000000000000000042"));
        entity.SetAttributeRawValue("IssuerUri", issuer);
        entity.SetAttributeRawValue("ClientId", clientId);
        entity.SetAttributeRawValue("ClientSecret", secret);
        entity.SetAttributeRawValue("TenantId", tenantId);

        var resultSet = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => resultSet.Items).Returns(new List<RtEntity> { entity });
        A.CallTo(() => resultSet.TotalCount).Returns(1);
        A.CallTo(() => _tenantRepository.GetRtEntitiesByTypeAsync(
                A<IOctoSession>._, ServiceAccountType, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Returns(resultSet);
    }

    private void SetupNoConfiguration()
    {
        var resultSet = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => resultSet.Items).Returns(new List<RtEntity>());
        A.CallTo(() => resultSet.TotalCount).Returns(0);
        A.CallTo(() => _tenantRepository.GetRtEntitiesByTypeAsync(
                A<IOctoSession>._, ServiceAccountType, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .Returns(resultSet);
    }

    private ServiceAccountTokenService CreateService(IdentityEndpointHandler handler,
        AdapterOptions? adapterOptions = null, MeshAdapterConfiguration? meshConfiguration = null,
        ILogger<ServiceAccountTokenService>? logger = null, ISecretAttributeProtector? protector = null)
    {
        // AB#9776: the stub identity service IS the adapter's own one by default - its issuer is the
        // bearer-validation authority - so the token requests of a test reach it only through the own-issuer
        // path. Tests of the refusal pass their own MeshAdapterConfiguration.
        return new ServiceAccountTokenService(logger ?? NullLogger<ServiceAccountTokenService>.Instance,
            new HttpClient(handler, disposeHandler: false), adapterOptions,
            meshConfiguration ?? new MeshAdapterConfiguration { AuthorityUrl = Issuer }, protector);
    }

    /// <summary>The adapter's OWN confidential client (AB#5072) — what the impersonation path runs on.</summary>
    private static AdapterOptions OwnIdentity(string? issuerUri = null)
    {
        return new AdapterOptions
        {
            ClientId = OwnClientId,
            ClientSecret = OwnClientSecret,
            IssuerUri = issuerUri,
            DedicatedTenantId = null
        };
    }

    private const string OwnClientId = "octo-mesh-adapter";
    private const string OwnClientSecret = "the-adapters-own-secret";

    [Fact]
    public async Task AcquireDelegatedTokenAsync_SendsTheOnBehalfOfGrantWithTheContractedParameters()
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("delegated-access-token", expiresIn: 300));
        var service = CreateService(handler);

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Equal("delegated-access-token", TestJwt.LabelOf(token));

        var form = handler.LastTokenForm;
        Assert.NotNull(form);

        // The exact wire contract of OnBehalfOfGrantValidator in octo-identity-services (AB#5026).
        Assert.Equal("urn:meshmakers:params:oauth:grant-type:on-behalf-of", form!["grant_type"]);
        Assert.Equal(SubjectToken, form["subject_token"]);
        Assert.Equal("urn:ietf:params:oauth:token-type:access_token", form["subject_token_type"]);
        Assert.Equal($"tenant:{TenantId}", form["acr_values"]);
        Assert.Contains("octo_api", form["scope"]);

        // The service account authenticates with its OWN client credentials — the delegation
        // validator only runs after the identity service has proven client_id. IdentityModel's
        // default credential style puts them into the Basic authorization header. With a usable
        // secret the AB#5114 impersonation parameter must NOT appear.
        Assert.False(form.ContainsKey("requested_client_id"));
        AssertClientAuthentication(handler, form);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_NeverWritesTheUserBoundTokenIntoTheProcessWideAccessToken()
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("delegated-access-token", expiresIn: 300));
        var service = CreateService(handler);

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Equal("delegated-access-token", TestJwt.LabelOf(token));
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_IdentityRejectsTheGrant_ReturnsNullWithoutTouchingTheServiceIdentity()
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenError(HttpStatusCode.BadRequest,
                """{"error":"invalid_target","error_description":"the subject_token belongs to a different tenant"}"""));
        var service = CreateService(handler);

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_TokenEndpointUnreachable_ReturnsNullInsteadOfThrowing()
    {
        var handler = new IdentityEndpointHandler(
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")));
        var service = CreateService(handler);

        Assert.Null(await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_DiscoveryThrows_ReturnsNullInsteadOfPropagating()
    {
        // AB#4541 shape: a placeholder IssuerUri left behind by a blueprint re-apply makes OIDC
        // discovery THROW ("Malformed URL") rather than report an error. The method promises null
        // on failure, so the caller — not this method — decides that it is fatal.
        SetupConfiguration(tenantId: TenantId, issuer: "https://identity.invalid");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300))
        {
            FailDiscovery = true
        };
        var service = CreateService(handler);

        Assert.Null(await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_NoSubjectToken_ReturnsNullWithoutCallingIdentity()
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var service = CreateService(handler);

        Assert.Null(await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, string.Empty,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_ConfigurationWithoutTenantId_UsesTheAdaptersOwnTenant()
    {
        // AB#5115: an empty TenantId on the configuration is the DEFAULT, not damage — it means
        // "the tenant this adapter runs for". The AB#5031 hard requirement ("the grant needs
        // acr_values=tenant:X") now only fails when the adapter does not know its tenant either.
        SetupConfiguration(tenantId: null);
        A.CallTo(() => _tenantRepository.TenantId).Returns("adapter-tenant");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("delegated-access-token", expiresIn: 300));
        var service = CreateService(handler);

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Equal("delegated-access-token", TestJwt.LabelOf(token));
        Assert.Equal("tenant:adapter-tenant", handler.LastTokenForm!["acr_values"]);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_WithoutATenantAnywhere_ReturnsNull()
    {
        // The residue of the AB#5031 hard requirement: the grant is same-tenant and the identity
        // service needs acr_values=tenant:X to wire the request to a tenant at all. With AB#5115 it
        // only fires when BOTH the configuration and the adapter itself are tenant-less.
        SetupConfiguration(tenantId: null);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var service = CreateService(handler, new AdapterOptions { DedicatedTenantId = null });

        Assert.Null(await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_ConfigurationMissing_ReturnsNull()
    {
        SetupNoConfiguration();
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var service = CreateService(handler);

        Assert.Null(await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public void TheServiceCannotReachTheAdaptersProcessWideTokenHolder()
    {
        // AB#8699: the process-wide IServiceClientAccessToken is the adapter's own identity, shared by every
        // pipeline. No constructor takes it and no field holds it, so no grant path of this service can write a
        // service-account token into it (the former EnsureTokenAsync did, keyed by nothing).
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(ServiceAccountTokenService);
        Assert.All(type.GetConstructors(all), ctor => Assert.DoesNotContain(ctor.GetParameters(),
            p => typeof(IServiceClientAccessToken).IsAssignableFrom(p.ParameterType)));
        Assert.DoesNotContain(type.GetFields(all),
            f => typeof(IServiceClientAccessToken).IsAssignableFrom(f.FieldType));
        Assert.Null(typeof(IServiceAccountTokenService).GetMethod("EnsureTokenAsync"));
    }

    // ---------------------------------------------------------------------------------------------
    // AcquireServiceAccountTokenAsync (AB#8658): the account's own token, RETURNED — never written into
    // the process-wide IServiceClientAccessToken, which is the adapter's identity.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_ReturnsTheTokenAndLeavesTheAdapterIdentityAlone()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["KnowledgeCurator"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal("client_credentials", handler.LastTokenForm!["grant_type"]);
        Assert.Equal($"tenant:{TenantId}", handler.LastTokenForm["acr_values"]);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_IsCachedUntilShortlyBeforeExpiry()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600), expiresIn: 3600));
        var service = CreateService(handler);

        var first = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);
        var callsAfterFirst = handler.CallCount;
        var second = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal(first, second);
        Assert.Equal(callsAfterFirst, handler.CallCount);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_AnotherIssuerWithTheSameClientIsNotServedFromTheCache()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600), expiresIn: 3600));
        var service = CreateService(handler);

        Assert.NotNull(await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken));
        var requestsAfterFirst = handler.RequestUris.Count;

        // Same tenant and client id, but a foreign identity target (AB#9776): neither asked nor served the
        // cached token of the own issuer.
        SetupConfiguration(tenantId: TenantId, issuer: "https://other-identity.example.com");
        var second = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(second);
        Assert.Equal(requestsAfterFirst, handler.RequestUris.Count);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_AnAlmostExpiredTokenIsNotReused()
    {
        // expires within the 60 s skew: the next call must ask again.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 30), expiresIn: 30));
        var service = CreateService(handler);

        await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);
        var callsAfterFirst = handler.CallCount;
        await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.True(handler.CallCount > callsAfterFirst);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_ARefusedRequestReturnsNull()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenError(
            HttpStatusCode.BadRequest, """{"error":"invalid_client"}"""));

        var token = await CreateService(handler).AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_AMissingConfigurationReturnsNullWithoutARequest()
    {
        SetupNoConfiguration();
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));

        var token = await CreateService(handler).AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
        Assert.Equal(0, handler.CallCount);
    }

    // ---------------------------------------------------------------------------------------------
    // AcquireServiceAccountIdentityAsync (AB#5028): who the service account IS. Roles are not on the
    // ServiceAccountConfiguration entity — the only place they exist is the issued token's claims.
    // ---------------------------------------------------------------------------------------------

    private static readonly ServiceAccountCredentials Credentials =
        new(Issuer, ClientId, ClientSecret, TenantId);

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_ReadsSubjectAndRolesOutOfTheIssuedToken()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId,
                roles: ["CommunicationManagement", "Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        // A client-credentials token carries no 'sub'; client_id is the subject the engine stamps and
        // filters on — the same precedence the MCP server's resolver uses.
        Assert.Equal(ClientId, identity!.SubjectId);
        Assert.Equal(["CommunicationManagement", "Accounting"], identity.Roles);
        Assert.Equal("client_credentials", handler.LastTokenForm!["grant_type"]);
        Assert.Equal($"tenant:{TenantId}", handler.LastTokenForm["acr_values"]);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_CarriesTheIssuedTokensClientId_ForTheLogLines()
    {
        // The write-guard log lines name the account by the issued token's client_id, never the subject.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: "sub-42", clientId: ClientId, roles: [], expiresInSeconds: 3600),
            expiresIn: 3600));

        var identity = await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Equal(ClientId, identity!.ClientId);
        Assert.Equal("sub-42", identity.SubjectId);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_IdentityLine_NamesTheClient_NeverTheSubject()
    {
        // AB#10636: the "resolved service account identity" line names the client and the role count; a token's
        // 'sub' (a user's runtime id when the account impersonates one) never reaches the log.
        const string subject = "6600000000000000000000ff";
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: subject, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var logger = new CallerBinding.NoSubjectLogLineTests.CapturingLogger<ServiceAccountTokenService>();

        var identity = await CreateService(handler, logger: logger).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Equal(subject, identity!.SubjectId);
        Assert.Contains(logger.Lines, l => l.Contains("Resolved service account identity", StringComparison.Ordinal)
                                           && l.Contains(ClientId, StringComparison.Ordinal));
        Assert.All(logger.Lines, l => Assert.DoesNotContain(subject, l, StringComparison.Ordinal));
        Assert.All(logger.Values, v => Assert.DoesNotContain(subject, v, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_ASingleRoleIsNotAnArray()
    {
        // A JWT emits one role as a bare string and several as an array. Reading only the array shape
        // would make an account with exactly one role look role-less — which fails silently.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));

        var identity = await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Equal(["Accounting"], identity!.Roles);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_ASubjectClaimWins()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: "sub-42", clientId: ClientId, roles: [], expiresInSeconds: 3600),
            expiresIn: 3600));

        var identity = await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Equal("sub-42", identity!.SubjectId);
        Assert.Empty(identity.Roles);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_SecondCallIsAnsweredFromTheCache()
    {
        // Every scoped session of every execution asks for this. A round trip per pipeline run would
        // be paid by exactly the high-frequency event triggers the lazy resolution exists to protect.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler);

        var first = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);
        var second = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Equal(first!.SubjectId, second!.SubjectId);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_ADifferentClientIsNotServedFromAnotherCacheEntry()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler);

        await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);
        await service.AcquireServiceAccountIdentityAsync(Credentials with { ClientId = "another-client" },
            TenantId, TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_AnAlmostExpiredTokenIsNotCached()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 1),
            expiresIn: 1));
        var service = CreateService(handler);

        await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);
        await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        // The cached entry expires a minute before the token does, so a one-second token is never reused.
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_AnOpaqueTokenYieldsNoIdentity()
    {
        // Inventing an empty-role identity would look like a correctly resolved account with no
        // permissions — the failure mode that goes unnoticed everywhere downstream.
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.RawTokenResponse("an-opaque-reference-token", expiresIn: 3600));

        Assert.Null(await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_IdentityRefusesTheClient_ReturnsNull()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenError(
            HttpStatusCode.BadRequest, """{"error":"invalid_client"}"""));

        Assert.Null(await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_NeverTouchesTheProcessWideServiceIdentity()
    {
        // This call answers an identity question; it does not hand out a credential, and it must not
        // overwrite the adapter's own service token towards the communication controller.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));

        await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

    }

    // ---------------------------------------------------------------------------------------------
    // AcquireSubjectTokenAsync (AB#9767): the account's own verified token of the pipeline's tenant,
    // the subject of the cross-tenant exchange (AB#9777).
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AcquireSubjectTokenAsync_ReturnsTheVerifiedTokenOfThePipelinesTenant()
    {
        var token = TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600);
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(token, expiresIn: 3600));

        var subjectToken = await CreateService(handler).AcquireSubjectTokenAsync(Credentials,
            TestContext.Current.CancellationToken);

        Assert.Equal(token, subjectToken);
        Assert.Equal("client_credentials", handler.LastTokenForm!["grant_type"]);
        Assert.Equal($"tenant:{TenantId}", handler.LastTokenForm["acr_values"]);
    }

    [Theory]
    [InlineData("another-tenant", Issuer, false)]
    [InlineData(TenantId, "https://foreign-identity.test", false)]
    [InlineData(TenantId, Issuer, true)]
    public async Task AcquireSubjectTokenAsync_AnUnverifiableTokenIsNeverHandedOut(string tokenTenant, string tokenIssuer,
        bool foreignKey)
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600,
                issuer: tokenIssuer, tenantId: tokenTenant, signWith: foreignKey ? RSA.Create(2048) : null),
            expiresIn: 3600));

        Assert.Null(await CreateService(handler).AcquireSubjectTokenAsync(Credentials,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcquireSubjectTokenAsync_AForeignConfiguredIssuerIsRefused_BeforeAnyRequest()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600), expiresIn: 3600));

        Assert.Null(await CreateService(handler).AcquireSubjectTokenAsync(
            Credentials with { IssuerUri = "https://foreign-identity.test" }, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    // ---------------------------------------------------------------------------------------------
    // AB#5029: the semantics of the SA ∩ user intersection, on the adapter side of the delegation
    // grant. The intersection itself is computed by the identity service (AB#5026); what the adapter
    // owns is how it reacts to the result — and the load-bearing part of that is the degenerate case.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AcquireDelegatedTokenAsync_AnEmptyRoleIntersectionIsASuccess_TheTokenSimplyCarriesNoRoles()
    {
        // 🔴 THE property this test exists to protect. An empty intersection — a caller and a service
        // account with no role in common — is not an error condition anywhere: the identity service
        // issues a perfectly valid token that happens to carry no role claims, and the only symptom is
        // that the delegated call returns nothing. That IS the fail-closed behaviour, and it is what
        // makes the mode safe.
        //
        // The tempting "repair" is to notice the empty role set here and treat it as a failed
        // acquisition. That must never happen: AnthropicAiQueryNode turns a null token into a hard
        // failure (AnthropicAiQueryNodeDelegationTests), so rejecting a role-less token would turn a
        // correctly restricted answer ("you may not see anything") into an outage ("the assistant is
        // broken") — and the pressure to then relax it back towards the service account's own reach
        // is exactly how a delegation feature loses its point.
        var roleless = TestJwt.Create(subject: "user-42", clientId: null, roles: [], expiresInSeconds: 300);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse(roleless, expiresIn: 300));
        var service = CreateService(handler);

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Equal(roleless, token);

        // And it is handed back verbatim — no substitution, no enrichment from the service account.
        Assert.True(JwtPayloadReader.TryRead(token, out var claims));
        Assert.Empty(claims.Roles);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_TheSubjectStaysTheCaller_NotTheServiceAccount()
    {
        // AB#5029, rule 2: the issued token runs on the CALLER's sub. Owner-scoped checks downstream
        // (RtCreatedBy, ownerAttributePath — AB#4978) therefore ask about the human, not about the
        // account acting for them. The adapter must not rewrite that, and it must not fall back to
        // its own client id when the token has one.
        var delegated = TestJwt.Create(subject: "user-42", clientId: ClientId,
            roles: ["Accounting"], expiresInSeconds: 300);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse(delegated, expiresIn: 300));

        var token = await CreateService(handler).AcquireDelegatedTokenAsync(
            _tenantRepository, WellKnownName, SubjectToken, TestContext.Current.CancellationToken);

        Assert.True(JwtPayloadReader.TryRead(token, out var claims));
        Assert.Equal("user-42", claims.Subject);
        Assert.NotEqual(ClientId, claims.Subject);
        Assert.Equal(["Accounting"], claims.Roles);

        // The caller's own token went out as subject_token — the intersection is over the two
        // parties the grant names, and the caller is one of them by presenting exactly this.
        Assert.Equal(SubjectToken, handler.LastTokenForm!["subject_token"]);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_NeverRequestsOfflineAccess()
    {
        // The intersection is computed at issuance, so a refresh token would freeze it and keep a
        // revoked role alive for the lifetime of the refresh. The identity service rejects the scope
        // outright for that reason, so asking would fail the whole request.
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("delegated-access-token", expiresIn: 300));

        await CreateService(handler).AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.DoesNotContain("offline_access", handler.LastTokenForm!["scope"], StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------------------------------
    // AB#5115: empty issuer/tenant on a ServiceAccountConfiguration mean "the adapter's own
    // installation and tenant". The resolution chain is shared by all three acquisition paths; it is
    // exercised here through AcquireServiceAccountTokenAsync and AcquireServiceAccountIdentityAsync, and the host of
    // the token request names the issuer that won.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task IssuerResolution_AnEmptyIssuerMeansTheAdaptersOwnInstallation()
    {
        SetupConfiguration(tenantId: TenantId, issuer: "");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(issuerUri: "https://own.example.com"));

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("own.example.com", handler.LastTokenRequestUri!.Host);
        Assert.Equal("service-account-token", TestJwt.LabelOf(token));
    }

    [Fact]
    public async Task IssuerResolution_TheUnresolvedServiceAuthorityTokenCountsAsEmpty()
    {
        // An older communication controller projects the deploy-time template token unresolved into
        // the configuration. That is the same statement as an empty IssuerUri — compared without
        // case sensitivity — and must not be sent to OIDC discovery as if it were an address.
        SetupConfiguration(tenantId: TenantId, issuer: "{{Service.Authority}}");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(issuerUri: "https://own.example.com"));

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("own.example.com", handler.LastTokenRequestUri!.Host);
    }

    [Fact]
    public async Task IssuerResolution_WithoutAnOwnIssuerTheBearerValidationAuthorityIsUsed()
    {
        // Adapter:AuthorityUrl is the authority incoming bearers (FromHttpRequest@2) are validated
        // against — on this adapter it doubles as the last issuer fallback, because wherever secured
        // trigger routes work it is configured.
        SetupConfiguration(tenantId: TenantId, issuer: "");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(issuerUri: null),
            new MeshAdapterConfiguration { AuthorityUrl = "https://authority.example.com" });

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("authority.example.com", handler.LastTokenRequestUri!.Host);
    }

    [Fact]
    public async Task IssuerResolution_AllSourcesEmpty_FailsNamingEverySource()
    {
        SetupConfiguration(tenantId: TenantId, issuer: "");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, new AdapterOptions { DedicatedTenantId = null },
            new MeshAdapterConfiguration { AuthorityUrl = "" }, logger);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.CallCount);
        Assert.Null(token);

        // The operator must learn every place that could have answered, not just "no issuer".
        var error = Assert.Single(logger.Messages, m => m.Contains("No issuer"));
        Assert.Contains("Adapter:IssuerUri", error);
        Assert.Contains("Adapter:AuthorityUrl", error);
    }

    [Fact]
    public async Task Discovery_AMixedHostDocumentIsAccepted()
    {
        // Seen in-cluster (AB#5111/AB#5115): the identity service derives most discovery endpoints
        // from the REQUEST host (https://mac.local:5003) but at least check_session_iframe from its
        // fixed canonical issuer (https://localhost:5003). IdentityModel's default policy rejects
        // that whole document as "Endpoint is on a different host than authority" — so endpoint
        // validation is off alongside issuer-name validation: the document comes from the trusted,
        // TLS-authenticated IssuerUri anyway, and this test pins that policy.
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300))
        {
            MixedHostDiscovery = true
        };
        var service = CreateService(handler);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("service-account-token", TestJwt.LabelOf(token));
    }

    [Fact]
    public async Task TenantResolution_TheConfigurationsOwnTenantIsUsedWhenItIsThePipelinesTenant()
    {
        A.CallTo(() => _tenantRepository.TenantId).Returns(TenantId);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));

        await CreateService(handler).AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal($"tenant:{TenantId}", handler.LastTokenForm!["acr_values"]);
    }

    [Fact]
    public async Task TenantResolution_AnEmptyTenantFallsBackToTheAdaptersTenant()
    {
        SetupConfiguration(tenantId: null);
        A.CallTo(() => _tenantRepository.TenantId).Returns("adapter-tenant");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));

        await CreateService(handler).AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("tenant:adapter-tenant", handler.LastTokenForm!["acr_values"]);
    }

    // ---------------------------------------------------------------------------------------------
    // AB#5114 v1: impersonation acquisition. ONE decision, shared by every path: a usable secret on
    // the configuration keeps the pre-AB#5114 wire shape byte-for-byte; without one the adapter's
    // OWN client credentials carry the request — through the impersonation grant for ambient tokens,
    // through the on-behalf-of grant with requested_client_id for delegated ones.
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("<insert client secret here>", true)]
    [InlineData("TODO_SET_CLIENT_SECRET", true)]
    [InlineData("s3cr3t", true)]
    public void IsSecretUsable_OnlyAnEmptySecretMeansNoSecret(string? secret, bool expected)
    {
        Assert.Equal(expected, ServiceAccountTokenService.IsSecretUsable(secret));
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_AUsableSecretKeepsTheLegacyGrant_EvenWhenTheAdapterHasOwnCredentials()
    {
        // Regression guard: a configuration that carries its own secret is an explicit statement and
        // must keep working exactly as before AB#5114 — the adapter's identity stays out of it.
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity());

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        var form = handler.LastTokenForm!;
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.False(form.ContainsKey("requested_client_id"));
        AssertClientAuthentication(handler, form);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_APlaceholderSecretWithOwnCredentials_ImpersonatesTheServiceAccount()
    {
        SetupConfiguration(tenantId: TenantId, secret: "<insert client secret here>");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("impersonated-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity());

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        // The exact wire contract of the identity-side impersonation validator (AB#5114): the
        // ADAPTER authenticates, the target account is named, the tenant is pinned via acr_values.
        var form = handler.LastTokenForm!;
        Assert.Equal("urn:meshmakers:params:oauth:grant-type:impersonate", form["grant_type"]);
        Assert.Equal(ClientId, form["requested_client_id"]);
        Assert.Equal($"tenant:{TenantId}", form["acr_values"]);
        Assert.Contains("octo_api", form["scope"]);
        AssertClientAuthentication(handler, form, OwnClientId, OwnClientSecret);

        // The response is CC-shaped for the service account, so it IS the service identity.
        Assert.Equal("impersonated-token", TestJwt.LabelOf(token));
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_ASecretTypedClientSecret_IsDecryptedInProcess()
    {
        // AB#5538: after System.Communication 3.40 ClientSecret reads as an RtSecretValue. Read with
        // "as string" it was null - and an empty secret silently selects impersonation (AB#5114).
        var protector = Secrets.SecretTestSupport.CreateProtector();
        SetupConfigurationWithSecretValue(TenantId, protector.Protect(ClientSecret));
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(), protector: protector);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        var form = handler.LastTokenForm!;
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.False(form.ContainsKey("requested_client_id"));
        AssertClientAuthentication(handler, form);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_ASecretWithAnUnknownKeyId_NeverFallsBackToImpersonation()
    {
        // Decisions 2026-10-06, item 2: KeyMissing is "stored but unusable" - no token, and no
        // impersonation either (that would silently change the identity the pipeline runs as).
        var foreign = Secrets.SecretTestSupport.CreateProtector("k9");
        SetupConfigurationWithSecretValue(TenantId, foreign.Protect(ClientSecret));
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, OwnIdentity(), logger: logger,
            protector: Secrets.SecretTestSupport.CreateProtector());

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.CallCount);
        Assert.Null(token);
        Assert.Contains(logger.Messages, m => m.Contains("'k9'") && m.Contains("not in the key ring"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(ClientSecret));
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_ATamperedSecret_NeverFallsBackToImpersonation()
    {
        var protector = Secrets.SecretTestSupport.CreateProtector();
        var envelope = protector.Protect(ClientSecret).Envelope!;
        var flipped = envelope[^2] == 'A' ? 'B' : 'A';
        SetupConfigurationWithSecretValue(TenantId, RtSecretValue.Protected(envelope[..^2] + flipped + envelope[^1]));
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, OwnIdentity(), logger: logger, protector: protector);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.CallCount);
        Assert.Null(token);
        Assert.Contains(logger.Messages, m => m.Contains("cannot be decrypted"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(ClientSecret));
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_APlaceholderLookingProtectedSecret_IsAnOrdinarySecret()
    {
        // Decisions 2026-10-06, item 1: a "<...>" value entered through an API is a real secret.
        var protector = Secrets.SecretTestSupport.CreateProtector();
        SetupConfigurationWithSecretValue(TenantId, protector.Protect("<insert client secret here>"));
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(), protector: protector);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        var form = handler.LastTokenForm!;
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.False(form.ContainsKey("requested_client_id"));
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_StrictModeRejectingALegacySecret_NeverFallsBackToImpersonation()
    {
        SetupConfigurationWithSecretValue(TenantId, RtSecretValue.LegacyPlaintext(ClientSecret));
        var strict = A.Fake<ISecretAttributeProtector>();
        A.CallTo(() => strict.IsConfigured).Returns(true);
        A.CallTo(() => strict.DescribeSecret(A<RtSecretValue>._, A<SecretAccessContext?>._))
            .Returns(new SecretReadInfo(SecretValueState.Set, SecretStorageForm.Plaintext, null, null));
        A.CallTo(() => strict.Unprotect(A<RtSecretValue>._, A<SecretAccessContext?>._))
            .Throws(new LegacyPlaintextSecretRejectedException(TenantId));
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, OwnIdentity(), logger: logger, protector: strict);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.CallCount);
        Assert.Contains(logger.Messages, m => m.Contains("cannot be decrypted"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(ClientSecret));
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_AnUnsetSecretTypedClientSecret_SelectsImpersonation()
    {
        // A legacy clear-text seed placeholder in a Secret slot reads as "not set" until the migration
        // converts it - the AB#5114 path, as for an empty string.
        SetupConfigurationWithSecretValue(TenantId, RtSecretValue.LegacyPlaintext("<insert client secret here>"));
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("impersonated-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(), protector: Secrets.SecretTestSupport.CreateProtector());

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("urn:meshmakers:params:oauth:grant-type:impersonate", handler.LastTokenForm!["grant_type"]);
    }

    [Fact]
    public async Task AcquireServiceAccountTokenAsync_NoSecretAndNoOwnCredentials_FailsNamingBothWaysOut()
    {
        SetupConfiguration(tenantId: TenantId, secret: null);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, new AdapterOptions { DedicatedTenantId = null }, logger: logger);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, handler.CallCount);
        Assert.Null(token);

        // Both repairs must be named: store a secret on the configuration, or give the adapter its
        // own identity plus a MayActAs grant.
        var error = Assert.Single(logger.Messages, m => m.Contains("no usable ClientSecret"));
        Assert.Contains("ClientSecret", error);
        Assert.Contains("MayActAs", error);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_WithoutASecret_ImpersonatesAndCachesUnderTheTargetClient()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler, OwnIdentity());

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials with { ClientSecret = null },
            TenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        // The issued token runs as the TARGET account, so the target is the identity — never the
        // adapter's own client.
        Assert.Equal(ClientId, identity!.SubjectId);
        Assert.Equal(["Accounting"], identity.Roles);

        var form = handler.LastTokenForm!;
        Assert.Equal("urn:meshmakers:params:oauth:grant-type:impersonate", form["grant_type"]);
        Assert.Equal(ClientId, form["requested_client_id"]);
        Assert.Equal($"tenant:{TenantId}", form["acr_values"]);
        AssertClientAuthentication(handler, form, OwnClientId, OwnClientSecret);

        // Cached in the same (TenantId, ClientId)-keyed cache as the legacy path, keyed by the
        // target account — a second resolution costs no round trip.
        await service.AcquireServiceAccountIdentityAsync(Credentials with { ClientSecret = null },
            TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task AcquireServiceAccountIdentityAsync_AnEmptyIssuerIsResolvedAgainstTheAdapter()
    {
        // The identity-resolution path reads the credentials the controller projected — which since
        // AB#5115 may legitimately carry no issuer at all.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler, OwnIdentity(issuerUri: "https://own.example.com"));

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials with { IssuerUri = "" },
            TenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        Assert.Equal("own.example.com", handler.LastTokenRequestUri!.Host);
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_WithoutASecret_TheAdapterAuthenticatesAndNamesTheAccount()
    {
        // AB#5114 on the delegated path: same on-behalf-of grant, but the ADAPTER's own client
        // authenticates and requested_client_id names the secret-less service account. The
        // subject_token / acr semantics of AB#5031 are untouched.
        SetupConfiguration(tenantId: TenantId, secret: null);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("delegated-access-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity());

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Equal("delegated-access-token", TestJwt.LabelOf(token));

        var form = handler.LastTokenForm!;
        Assert.Equal("urn:meshmakers:params:oauth:grant-type:on-behalf-of", form["grant_type"]);
        Assert.Equal(SubjectToken, form["subject_token"]);
        Assert.Equal("urn:ietf:params:oauth:token-type:access_token", form["subject_token_type"]);
        Assert.Equal($"tenant:{TenantId}", form["acr_values"]);
        Assert.Equal(ClientId, form["requested_client_id"]);
        AssertClientAuthentication(handler, form, OwnClientId, OwnClientSecret);

        // Still user-bound, still never the process-wide service identity (AB#5031).
    }

    [Fact]
    public async Task AcquireDelegatedTokenAsync_WithoutASecretAndWithoutOwnCredentials_ReturnsNull()
    {
        SetupConfiguration(tenantId: TenantId, secret: null);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, new AdapterOptions { DedicatedTenantId = null }, logger: logger);

        Assert.Null(await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
        Assert.Contains(logger.Messages, m => m.Contains("MayActAs"));
    }

    // ---------------------------------------------------------------------------------------------
    // AB#9776: own issuer only. The IssuerUri and TenantId of a ServiceAccountConfiguration are
    // tenant-editable, so they may never decide where credentials go or whose roles a pipeline gets.
    // Each test is one abuse case; the stub answers EVERY host, so a request to a foreign issuer would
    // succeed - the assertions on RequestUris prove that none left the adapter.
    // ---------------------------------------------------------------------------------------------

    private const string ForeignIssuer = "https://evil.example.net";

    [Theory]
    [InlineData(ForeignIssuer)]
    [InlineData("http://identity.example.com")] // scheme downgrade of the own name
    [InlineData("https://identity.example.com:8443")] // another port on the own host
    [InlineData("https://attacker@identity.example.com")] // user info
    [InlineData("https://identity.example.com.evil.example.net")] // own name as a prefix of another host
    [InlineData("https://identity.example.com/other-tenant-issuer")] // another path on the own host
    [InlineData("https://identity.example.com/?redirect=evil")] // query
    [InlineData("{{service.identity}}")] // another template the controller could not resolve
    [InlineData("{{service.authority}}.evil.example.net")]
    [InlineData("identity.example.com")] // not an absolute URL
    public async Task OwnIssuerOnly_AConfigurationNamingAnotherIssuerIsRefusedBeforeAnyRequest(string issuer)
    {
        SetupConfiguration(tenantId: TenantId, issuer: issuer);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, logger: logger);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
        Assert.Empty(handler.RequestUris);
        Assert.Contains(logger.Messages, m => m.Contains("not this adapter's own identity service"));
    }

    [Fact]
    public async Task OwnIssuerOnly_WithoutASecretTheAdaptersOwnCredentialsNeverReachAForeignIssuer()
    {
        // The impersonation path (AB#5114) authenticates with the ADAPTER's client secret. Before AB#9776 a
        // configuration with an empty ClientSecret and a foreign IssuerUri made the adapter present that secret
        // to the foreign issuer.
        SetupConfiguration(tenantId: TenantId, issuer: ForeignIssuer, secret: null);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity());

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
        Assert.DoesNotContain(handler.RequestUris, u => u.Host == "evil.example.net");
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task OwnIssuerOnly_TheIdentityPathRefusesAForeignIssuerWithoutSendingTheAdaptersCredentials()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: 3600, issuer: ForeignIssuer), expiresIn: 3600));
        var service = CreateService(handler, OwnIdentity());

        var identity = await service.AcquireServiceAccountIdentityAsync(
            Credentials with { IssuerUri = ForeignIssuer, ClientSecret = null },
            TenantId, TestContext.Current.CancellationToken);

        Assert.Null(identity);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task OwnIssuerOnly_TheDelegationPathRefusesAForeignIssuer()
    {
        SetupConfiguration(tenantId: TenantId, issuer: ForeignIssuer, secret: null);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity());

        var token = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task OwnIssuerOnly_AForeignIssuerIsRefusedEvenWhenTheIdentityIsCached()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600),
            expiresIn: 3600));
        var service = CreateService(handler);
        Assert.NotNull(await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken));

        var identity = await service.AcquireServiceAccountIdentityAsync(
            Credentials with { IssuerUri = ForeignIssuer }, TenantId, TestContext.Current.CancellationToken);

        Assert.Null(identity);
    }

    [Theory]
    [InlineData("https://identity.example.com/")] // trailing slash, as the identity service emits its issuer
    [InlineData("https://IDENTITY.example.com")] // host case
    [InlineData("https://identity.example.com:443")] // explicit default port
    [InlineData("  https://identity.example.com  ")] // surrounding blanks
    [InlineData("https://public.example.com")] // split-horizon name (Adapter:AdditionalValidIssuers)
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{{service.authority}}")]
    [InlineData(" {{SERVICE.AUTHORITY}} ")]
    [InlineData("{{ service.authority }}")]
    public async Task OwnIssuerOnly_EveryNameOfTheOwnIssuerIsAcceptedAndTheRequestGoesToTheOwnEndpoint(
        string issuer)
    {
        SetupConfiguration(tenantId: TenantId, issuer: issuer);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, OwnIdentity(issuerUri: "https://own.example.com"),
            new MeshAdapterConfiguration
            {
                AuthorityUrl = Issuer, AdditionalValidIssuers = ["https://public.example.com/"]
            });

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Equal("service-account-token", TestJwt.LabelOf(token));
        // The configured value is checked, never used as the address: every request went to Adapter:IssuerUri.
        Assert.All(handler.RequestUris, u => Assert.Equal("own.example.com", u.Host));
    }

    [Fact]
    public async Task OwnIssuerOnly_AnUnsignedTokenIsRefusedAndItsRolesAreNeverUsed()
    {
        // The AB#9776 reproduction: the token's claims were read without a signature check, so whoever answered
        // the token request chose the pipeline's roles.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: 3600, unsigned: true), expiresIn: 3600));
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Null(identity);
    }

    [Fact]
    public async Task OwnIssuerOnly_ATokenSignedWithAnUnpublishedKeyIsRefused()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: 3600, signWith: TestJwt.ForeignKey), expiresIn: 3600));
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);
        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(identity);
        Assert.Null(token);
    }

    [Fact]
    public async Task OwnIssuerOnly_AnExpiredTokenIsRefused()
    {
        // Signed, own issuer, own tenant - but past its exp (beyond the one-minute clock skew): a replayed or stale
        // token must not become the pipeline's service-account identity.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: -600), expiresIn: 3600));
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);
        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.Null(identity);
        Assert.Null(token);
    }

    [Fact]
    public async Task OwnIssuerOnly_ATokenNamingAnotherIssuerIsRefused()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["Accounting"], expiresInSeconds: 3600,
                issuer: ForeignIssuer), expiresIn: 3600));
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Null(identity);
    }

    [Theory]
    [InlineData("otherTenant")]
    [InlineData(null)] // issued for the system tenant
    public async Task OwnIssuerOnly_ATokenForAnotherTenantIsRefused(string? tokenTenant)
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: 3600, tenantId: tokenTenant), expiresIn: 3600));
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials,
            TenantId, TestContext.Current.CancellationToken);

        Assert.Null(identity);
    }

    [Fact]
    public async Task OwnIssuerOnly_AConfiguredTenantOtherThanThePipelinesIsRefusedBeforeAnyRequest()
    {
        A.CallTo(() => _tenantRepository.TenantId).Returns("pipeline-tenant");
        SetupConfiguration(tenantId: "otherTenant");
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("must-not-be-issued", expiresIn: 300));
        var logger = new CapturingLogger();
        var service = CreateService(handler, logger: logger);

        var token = await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);
        var delegated = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Null(token);
        Assert.Null(delegated);
        Assert.Empty(handler.RequestUris);
        Assert.Contains(logger.Messages, m => m.Contains("acts only in the pipeline's own tenant"));
    }

    [Theory]
    [InlineData("PIPELINE-TENANT")]
    [InlineData(" pipeline-tenant ")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task OwnIssuerOnly_TheTenantIsAlwaysThePipelinesOwnSpelling(string configuredTenant)
    {
        A.CallTo(() => _tenantRepository.TenantId).Returns("pipeline-tenant");
        SetupConfiguration(tenantId: configuredTenant);
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));

        var token = await CreateService(handler).AcquireServiceAccountTokenAsync(_tenantRepository,
            WellKnownName, TestContext.Current.CancellationToken);

        Assert.Equal("service-account-token", TestJwt.LabelOf(token));
        Assert.Equal("tenant:pipeline-tenant", handler.LastTokenForm!["acr_values"]);
    }

    [Fact]
    public async Task OwnIssuerOnly_NoTokenOrSecretAppearsInTheLog()
    {
        var unsigned = TestJwt.Create(subject: null, clientId: ClientId, roles: ["TenantAdministrator"],
            expiresInSeconds: 3600, unsigned: true);
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(unsigned, expiresIn: 3600));
        var logger = new CapturingLogger();
        var service = CreateService(handler, OwnIdentity(), logger: logger);

        await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);
        SetupConfiguration(tenantId: TenantId, issuer: ForeignIssuer, secret: null);
        await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);

        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(unsigned.Split('.')[1]));
        Assert.DoesNotContain(logger.Messages, m => m.Contains(ClientSecret) || m.Contains(OwnClientSecret));
    }

    [Theory]
    [InlineData("foreign-key")]
    [InlineData("foreign-issuer")]
    [InlineData("foreign-tenant")]
    public async Task OwnIssuerOnly_ADelegatedTokenThatFailsVerificationIsNeverHandedOut(string forgery)
    {
        // The delegated path returns the token to the caller, who presents it to the MCP server: an unverified
        // one would carry whatever identity the answering party chose.
        var token = forgery switch
        {
            "foreign-key" => TestJwt.Create(subject: "user-42", clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: 3600, signWith: TestJwt.ForeignKey),
            "foreign-issuer" => TestJwt.Create(subject: "user-42", clientId: ClientId,
                roles: ["TenantAdministrator"], expiresInSeconds: 3600, issuer: ForeignIssuer),
            _ => TestJwt.Create(subject: "user-42", clientId: ClientId, roles: ["TenantAdministrator"],
                expiresInSeconds: 3600, tenantId: "otherTenant")
        };
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(token, expiresIn: 3600));
        var service = CreateService(handler);

        var delegated = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.CallCount);
        Assert.Null(delegated);
    }

    [Fact]
    public async Task OwnIssuerOnly_AnIdentityForATenantOtherThanThePipelinesIsRefusedBeforeAnyRequest()
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler);
        // An identity of the account in its own tenant is cached; a caller naming that tenant from another
        // pipeline's tenant must neither get the cached entry nor cause a request.
        Assert.NotNull(await service.AcquireServiceAccountIdentityAsync(Credentials, TenantId,
            TestContext.Current.CancellationToken));
        handler.RequestUris.Clear();

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials, "pipeline-tenant",
            TestContext.Current.CancellationToken);

        Assert.Null(identity);
        Assert.Empty(handler.RequestUris);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task OwnIssuerOnly_AnIdentityWithoutAPipelineTenantIsRefusedBeforeAnyRequest(string pipelineTenant)
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, new AdapterOptions { DedicatedTenantId = TenantId });

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials, pipelineTenant,
            TestContext.Current.CancellationToken);

        Assert.Null(identity);
        Assert.Empty(handler.RequestUris);
    }

    [Fact]
    public async Task OwnIssuerOnly_AnIdentityIsRequestedForThePipelinesTenantWhenTheConfigurationNamesNone()
    {
        var handler = new IdentityEndpointHandler(
            IdentityEndpointHandler.TokenResponse("service-account-token", expiresIn: 300));
        var service = CreateService(handler, new AdapterOptions { DedicatedTenantId = "adapter-tenant" });

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials with { TenantId = null },
            TenantId, TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        Assert.Equal($"tenant:{TenantId}", handler.LastTokenForm!["acr_values"]);
    }

    [Fact]
    public async Task OwnIssuerOnly_ASymmetricallySignedTokenIsRefusedEvenWhenItsKeyIsPublished()
    {
        // HS256 with a key the discovery document publishes as "oct": the signature verifies, so only the
        // algorithm allow list refuses it.
        var secret = RandomNumberGenerator.GetBytes(32);
        var token = TestJwt.CreateWithAlgorithm("HS256", "hs-key", input => HMACSHA256.HashData(secret, input));
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(token, expiresIn: 3600))
        {
            Jwks = $$"""{"keys":[{"kty":"oct","use":"sig","alg":"HS256","kid":"hs-key","k":"{{TestJwt.Base64Url(secret)}}"}]}"""
        };
        var service = CreateService(handler);

        var identity = await service.AcquireServiceAccountIdentityAsync(Credentials, TenantId,
            TestContext.Current.CancellationToken);
        var delegated = await service.AcquireDelegatedTokenAsync(_tenantRepository, WellKnownName, SubjectToken,
            TestContext.Current.CancellationToken);

        Assert.Null(identity);
        Assert.Null(delegated);
    }

    [Fact]
    public async Task OwnIssuerOnly_AnEcdsaSignedTokenOfThePublishedKeyIsAccepted()
    {
        // The identity service signs with the key of its configured certificate; an ECDSA certificate gives
        // ES256, which stays accepted (only symmetric algorithms and none are refused).
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(false);
        var token = TestJwt.CreateWithAlgorithm("ES256", "ec-key",
            input => ecdsa.SignData(input, HashAlgorithmName.SHA256));
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(token, expiresIn: 3600))
        {
            Jwks = $$"""{"keys":[{"kty":"EC","use":"sig","alg":"ES256","kid":"ec-key","crv":"P-256","x":"{{TestJwt.Base64Url(parameters.Q.X!)}}","y":"{{TestJwt.Base64Url(parameters.Q.Y!)}}"}]}"""
        };

        var identity = await CreateService(handler).AcquireServiceAccountIdentityAsync(Credentials, TenantId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(identity);
        Assert.Contains("TenantAdministrator", identity!.Roles);
    }

    /// <summary>
    ///     Builds the compact-serialisation JWTs the identity stub hands out, signed RS256 with
    ///     <see cref="SigningKey" />, whose public half the stub publishes as its JWKS (AB#9776: the
    ///     adapter verifies the signature of every service-account token).
    /// </summary>
    private static class TestJwt
    {
        public const string KeyId = "test-signing-key";

        /// <summary>The stub identity service's signing key.</summary>
        public static readonly RSA SigningKey = CreateKey();

        /// <summary>A key the stub does NOT publish - a token signed with it is a forgery.</summary>
        public static readonly RSA ForeignKey = CreateKey();

        // RSA.Create generates its key lazily on first use; classes that first use it in parallel would each generate
        // a different key, so the key is forced here, in the type initializer.
        private static RSA CreateKey()
        {
            var key = RSA.Create(2048);
            key.ExportParameters(false);
            return key;
        }

        public static string Jwks()
        {
            var parameters = SigningKey.ExportParameters(false);
            return $$"""{"keys":[{"kty":"RSA","use":"sig","alg":"RS256","kid":"{{KeyId}}","n":"{{Segment(parameters.Modulus!)}}","e":"{{Segment(parameters.Exponent!)}}"}]}""";
        }

        public static string Create(string? subject, string? clientId, string[] roles, int expiresInSeconds,
            string? issuer = Issuer, string? tenantId = TenantId, string? label = null, RSA? signWith = null,
            bool unsigned = false)
        {
            var claims = new List<string>
            {
                $"\"exp\":{DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds).ToUnixTimeSeconds()}"
            };

            if (issuer != null)
            {
                claims.Add($"\"iss\":\"{issuer}\"");
            }

            if (tenantId != null)
            {
                claims.Add($"\"tenant_id\":\"{tenantId}\"");
            }

            if (label != null)
            {
                claims.Add($"\"jti\":\"{label}\"");
            }

            if (subject != null)
            {
                claims.Add($"\"sub\":\"{subject}\"");
            }

            if (clientId != null)
            {
                claims.Add($"\"client_id\":\"{clientId}\"");
            }

            if (roles.Length == 1)
            {
                claims.Add($"\"role\":\"{roles[0]}\"");
            }
            else if (roles.Length > 1)
            {
                claims.Add($"\"role\":[{string.Join(",", roles.Select(r => $"\"{r}\""))}]");
            }

            var signingInput = $"{Segment($$"""{"alg":"RS256","typ":"JWT","kid":"{{KeyId}}"}""")}."
                               + Segment("{" + string.Join(",", claims) + "}");
            if (unsigned)
            {
                // The AB#9776 reproduction: a token whose claims anybody can write.
                return signingInput + ".signature-not-verified";
            }

            var signature = (signWith ?? SigningKey).SignData(Encoding.ASCII.GetBytes(signingInput),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return signingInput + "." + Segment(signature);
        }

        /// <summary>
        ///     A token of the stub's issuer for <see cref="TenantId" /> with the header algorithm
        ///     <paramref name="algorithm" />, signed by <paramref name="sign" /> over the signing input.
        /// </summary>
        public static string CreateWithAlgorithm(string algorithm, string keyId, Func<byte[], byte[]> sign)
        {
            var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            var signingInput = $"{Segment($$"""{"alg":"{{algorithm}}","typ":"JWT","kid":"{{keyId}}"}""")}."
                               + Segment($$"""{"exp":{{exp}},"iss":"{{Issuer}}","tenant_id":"{{TenantId}}","client_id":"{{ClientId}}","role":"TenantAdministrator"}""");
            return signingInput + "." + Segment(sign(Encoding.ASCII.GetBytes(signingInput)));
        }

        public static string Base64Url(byte[] bytes) => Segment(bytes);

        /// <summary>The <c>jti</c> a minted token carries - the label a test asked the stub for.</summary>
        public static string? LabelOf(string? token)
        {
            if (token == null)
            {
                return null;
            }

            var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.TryGetProperty("jti", out var jti) ? jti.GetString() : null;
        }

        private static string Segment(string json) => Segment(Encoding.UTF8.GetBytes(json));

        private static string Segment(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    /// <summary>
    /// Asserts that the request carried the service account's own client credentials, whichever of
    /// the two OAuth-sanctioned places IdentityModel put them in (Basic header or post body).
    /// </summary>
    private static void AssertClientAuthentication(IdentityEndpointHandler handler,
        IReadOnlyDictionary<string, string> form, string expectedClientId = ClientId,
        string expectedClientSecret = ClientSecret)
    {
        if (form.TryGetValue("client_id", out var postedClientId))
        {
            Assert.Equal(expectedClientId, postedClientId);
            Assert.Equal(expectedClientSecret, form["client_secret"]);
            return;
        }

        var authorization = handler.LastTokenAuthorization;
        Assert.NotNull(authorization);
        Assert.Equal("Basic", authorization!.Scheme);

        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization.Parameter!));
        var separator = decoded.IndexOf(':');
        Assert.Equal(expectedClientId, Uri.UnescapeDataString(decoded[..separator]));
        Assert.Equal(expectedClientSecret, Uri.UnescapeDataString(decoded[(separator + 1)..]));
    }

    /// <summary>Collects formatted log messages so error texts naming the fix can be asserted.</summary>
    private sealed class CapturingLogger : ILogger<ServiceAccountTokenService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    // ---- AcquireLlmGatewayTokenAsync (AB#8691): the pipeline account's token for the central-key gateway ----

    [Fact]
    public async Task AcquireLlmGatewayTokenAsync_AsksForTheGatewayScopeOnly_AsTheServiceAccount()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600), expiresIn: 3600));
        var service = CreateService(handler);

        var token = await service.AcquireLlmGatewayTokenAsync(Credentials, TestContext.Current.CancellationToken);

        Assert.NotNull(token);
        var form = handler.LastTokenForm!;
        Assert.Equal("ai.llm.invoke", form["scope"]);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal($"tenant:{TenantId}", form["acr_values"]);
    }

    [Fact]
    public async Task AcquireLlmGatewayTokenAsync_IsCached_SeparatelyFromTheOctoApiToken()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600), expiresIn: 3600));
        var service = CreateService(handler);

        await service.AcquireLlmGatewayTokenAsync(Credentials, TestContext.Current.CancellationToken);
        await service.AcquireLlmGatewayTokenAsync(Credentials, TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.CallCount);

        // The octo_api token of the same account is a different token, never served from the gateway entry.
        await service.AcquireServiceAccountTokenAsync(_tenantRepository, WellKnownName,
            TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.CallCount);
        Assert.Contains("octo_api", handler.LastTokenForm!["scope"]);
    }

    [Fact]
    public async Task AcquireLlmGatewayTokenAsync_IdentityRefusesTheScope_ReturnsNull()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenError(
            System.Net.HttpStatusCode.BadRequest, """{"error":"invalid_scope"}"""));

        Assert.Null(await CreateService(handler).AcquireLlmGatewayTokenAsync(Credentials,
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("another-tenant", Issuer, false)]
    [InlineData(TenantId, "https://foreign-identity.test", false)]
    [InlineData(TenantId, Issuer, true)]
    public async Task AcquireLlmGatewayTokenAsync_AnUnverifiableTokenIsNeverHandedOutOrCached(string tokenTenant,
        string tokenIssuer, bool foreignKey)
    {
        // AB#9776 applies to the gateway token as well: a token of another tenant, another issuer or signed with a
        // foreign key is refused, and the refusal is not cached as a token.
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600,
                issuer: tokenIssuer, tenantId: tokenTenant, signWith: foreignKey ? RSA.Create(2048) : null),
            expiresIn: 3600));
        var service = CreateService(handler);

        Assert.Null(await service.AcquireLlmGatewayTokenAsync(Credentials, TestContext.Current.CancellationToken));
        Assert.Null(await service.AcquireLlmGatewayTokenAsync(Credentials, TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task AcquireLlmGatewayTokenAsync_AForeignConfiguredIssuerIsRefused_BeforeAnyRequest()
    {
        var handler = new IdentityEndpointHandler(IdentityEndpointHandler.TokenResponse(
            TestJwt.Create(subject: null, clientId: ClientId, roles: [], expiresInSeconds: 3600), expiresIn: 3600));

        Assert.Null(await CreateService(handler).AcquireLlmGatewayTokenAsync(
            Credentials with { IssuerUri = "https://foreign-identity.test" }, TestContext.Current.CancellationToken));
        Assert.Equal(0, handler.CallCount);
    }

    /// <summary>
    /// Answers the OIDC discovery document itself (IdentityModel always fetches it first) and hands
    /// every token request to the scripted step, recording the posted form so the wire contract can
    /// be asserted.
    /// </summary>
    private sealed class IdentityEndpointHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> tokenStep)
        : HttpMessageHandler
    {
        public Dictionary<string, string>? LastTokenForm { get; private set; }

        /// <summary>Every request the adapter sent, discovery and JWKS included (AB#9776).</summary>
        public List<Uri> RequestUris { get; } = [];

        /// <summary>Where the last token request went — its host names the issuer that won (AB#5115).</summary>
        public Uri? LastTokenRequestUri { get; private set; }

        /// <summary>The <c>Authorization</c> header of the last token request, if any.</summary>
        public System.Net.Http.Headers.AuthenticationHeaderValue? LastTokenAuthorization { get; private set; }

        /// <summary>Token requests only — the discovery fetch is not counted.</summary>
        public int CallCount { get; private set; }

        /// <summary>The JWKS the stub publishes instead of <see cref="TestJwt.Jwks" /> (AB#9776 algorithm tests).</summary>
        public string? Jwks { get; init; }

        /// <summary>Makes the discovery fetch throw the way an unreachable/malformed issuer does.</summary>
        public bool FailDiscovery { get; init; }

        /// <summary>
        ///     Emits the SPLIT-HORIZON document shape the real identity service produces: most
        ///     endpoints on the request host, but check_session_iframe on the fixed canonical host.
        /// </summary>
        public bool MixedHostDiscovery { get; init; }

        /// <summary>
        ///     Answers like the real identity service: a JWT given by the test is returned as it is; a plain
        ///     label is minted into a signed token of the stub's issuer for the requested tenant
        ///     (<c>acr_values=tenant:X</c>) and client, carrying the label as <c>jti</c>
        ///     (<see cref="TestJwt.LabelOf" />).
        /// </summary>
        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> TokenResponse(
            string accessToken, int expiresIn)
        {
            return async (request, cancellationToken) =>
            {
                var token = accessToken;
                if (!accessToken.Contains('.'))
                {
                    var form = await ReadFormAsync(request, cancellationToken);
                    var tenant = form.TryGetValue("acr_values", out var acr) && acr.StartsWith("tenant:")
                        ? acr["tenant:".Length..]
                        : null;
                    var client = form.TryGetValue("requested_client_id", out var requested)
                        ? requested
                        : form.GetValueOrDefault("client_id", ClientId);
                    token = TestJwt.Create(subject: null, clientId: client, roles: [], expiresInSeconds: expiresIn,
                        tenantId: tenant, label: accessToken);
                }

                return RawTokenBody(token, expiresIn);
            };
        }

        /// <summary>Returns <paramref name="accessToken" /> verbatim - an opaque reference token.</summary>
        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> RawTokenResponse(
            string accessToken, int expiresIn)
        {
            return (_, _) => Task.FromResult(RawTokenBody(accessToken, expiresIn));
        }

        private static HttpResponseMessage RawTokenBody(string accessToken, int expiresIn) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"access_token":"{{accessToken}}","token_type":"Bearer","expires_in":{{expiresIn}}}""",
                    Encoding.UTF8, "application/json")
            };

        private static async Task<Dictionary<string, string>> ReadFormAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Content == null)
            {
                return new Dictionary<string, string>();
            }

            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            return body.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(parts => Uri.UnescapeDataString(parts[0]),
                    parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty);
        }

        public static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> TokenError(
            HttpStatusCode statusCode, string body)
        {
            return (_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;

            if (path.Contains("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                if (FailDiscovery)
                {
                    throw new InvalidOperationException("Malformed URL");
                }

                if (path.EndsWith("/jwks", StringComparison.Ordinal))
                {
                    return Json(Jwks ?? TestJwt.Jwks());
                }

                // The endpoints are derived from the ADDRESS the service asked, not pinned to
                // one host, so a discovery document answered for https://own.example.com
                // advertises its endpoints there. The issuer stays fixed on purpose —
                // CreateDiscoveryRequest switches issuer-NAME validation off (split-horizon,
                // AB#4922), and this keeps that covered. MixedHostDiscovery additionally pins one
                // endpoint to the canonical host, the shape the real identity service emits.
                var authority = $"{request.RequestUri.Scheme}://{request.RequestUri.Authority}";
                var checkSession = MixedHostDiscovery
                    ? ",\n  \"check_session_iframe\": \"https://localhost:5003/connect/checksession\""
                    : string.Empty;
                return Json($$"""
                              {
                                "issuer": "{{Issuer}}",
                                "token_endpoint": "{{authority}}/connect/token",
                                "jwks_uri": "{{authority}}/.well-known/openid-configuration/jwks"{{checkSession}}
                              }
                              """);
            }

            CallCount++;
            LastTokenRequestUri = request.RequestUri;
            LastTokenAuthorization = request.Headers.Authorization;
            if (request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                LastTokenForm = body.Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(pair => pair.Split('=', 2))
                    .ToDictionary(parts => Uri.UnescapeDataString(parts[0]),
                        parts => parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty);
            }

            return await tokenStep(request, cancellationToken);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
