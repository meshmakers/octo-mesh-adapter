using FakeItEasy;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CrossTenant;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;
using Microsoft.Extensions.Logging;

namespace MeshAdapter.Sdk.Tests.Services.CallerBinding;

/// <summary>
///     AB#10636: no log line of the mesh adapter's caller binding, verified-caller directories, subject lookup and
///     cross-tenant proof names a subject (<c>sub</c>, the user's runtime id). One test per line that named it: the
///     resolved caller of a channel trigger, the three directories (e-mail, EntraID, phone), the subject lookup of an
///     id that is no runtime id, and the proof request's text for a user and for a service-account (client-credentials)
///     identity.
/// </summary>
public class NoSubjectLogLineTests
{
    private const string TenantId = "acme";
    private const string Subject = "6600000000000000000000ff";

    private static void AssertNoSubject<T>(CapturingLogger<T> logger, string subject = Subject)
    {
        Assert.NotEmpty(logger.Lines);
        Assert.All(logger.Lines, line => Assert.DoesNotContain(subject, line, StringComparison.Ordinal));
        Assert.All(logger.Values, v => Assert.DoesNotContain(subject, v, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChannelCallerBinder_ResolvedCaller_IsNotNamedBySubject()
    {
        var directory = A.Fake<IVerifiedCallerDirectory>();
        var principal = new VerifiedPrincipal(Subject, TenantId, "u@example.com", "U", ["Reader"]);
        A.CallTo(() => directory.ResolveAsync(A<string>._, A<ChannelSender>._, A<CancellationToken>._))
            .Returns(Task.FromResult<ResolvedCaller?>(new ResolvedCaller(principal, CallerTrustLevel.Strong)));
        var logger = new CapturingLogger<ChannelCallerBinder>();
        var binder = new ChannelCallerBinder(directory, logger);

        var result = await binder.BindAsync(TenantId, CallerBindingMode.BindingOptional,
            new ChannelSender(ChannelIdentifierKind.EmailAddress, "u@example.com", CallerTrustLevel.Weak),
            TestContext.Current.CancellationToken);

        Assert.Same(principal, result.Principal);
        AssertNoSubject(logger);
    }

    [Fact]
    public async Task EmailDirectory_ResolutionLine_IsNotNamedBySubject()
    {
        var lookup = A.Fake<IEmailUserLookup>();
        A.CallTo(() => lookup.FindByEmailAddressAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<EmailCallerRecord?>(new EmailCallerRecord(Subject, TenantId, "u@example.com", "u",
                ["Reader"], CallerTrustLevel.Strong)));
        var logger = new CapturingLogger<EmailVerifiedCallerDirectory>();

        var resolved = await new EmailVerifiedCallerDirectory(lookup, logger).ResolveAsync(TenantId,
            new ChannelSender(ChannelIdentifierKind.EmailAddress, "u@example.com", CallerTrustLevel.Strong),
            TestContext.Current.CancellationToken);

        Assert.Equal(Subject, resolved!.Principal.SubjectId);
        AssertNoSubject(logger);
    }

    [Fact]
    public async Task EntraIdDirectory_ResolutionLine_IsNotNamedBySubject()
    {
        var lookup = A.Fake<IEntraIdUserLookup>();
        A.CallTo(() => lookup.FindByObjectIdAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<EntraIdCallerRecord?>(new EntraIdCallerRecord(Subject, TenantId, "u@example.com",
                "u", ["Reader"], CallerTrustLevel.Strong)));
        var logger = new CapturingLogger<EntraIdVerifiedCallerDirectory>();

        var resolved = await new EntraIdVerifiedCallerDirectory(lookup, logger).ResolveAsync(TenantId,
            new ChannelSender(ChannelIdentifierKind.EntraIdObjectId, "11111111-2222-3333-4444-555555555555",
                CallerTrustLevel.Strong),
            TestContext.Current.CancellationToken);

        Assert.Equal(Subject, resolved!.Principal.SubjectId);
        AssertNoSubject(logger);
    }

    [Fact]
    public async Task PhoneDirectory_ResolutionLine_IsNotNamedBySubject()
    {
        var lookup = A.Fake<IPhoneUserLookup>();
        A.CallTo(() => lookup.FindByPhoneNumberAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<PhoneCallerRecord?>(new PhoneCallerRecord(Subject, TenantId, "u@example.com", "u",
                ["Reader"], CallerTrustLevel.Strong)));
        var logger = new CapturingLogger<PhoneVerifiedCallerDirectory>();

        var resolved = await new PhoneVerifiedCallerDirectory(lookup, logger).ResolveAsync(TenantId,
            new ChannelSender(ChannelIdentifierKind.PhoneNumber, "+436601234567", CallerTrustLevel.Strong),
            TestContext.Current.CancellationToken);

        Assert.Equal(Subject, resolved!.Principal.SubjectId);
        AssertNoSubject(logger);
    }

    [Fact]
    public async Task SubjectLookup_OfAnIdThatIsNoRuntimeId_IsNotNamedBySubject()
    {
        const string sourceUserId = "cross-tenant-source-user-4711";
        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TryFindTenantRepositoryAsync(TenantId))
            .Returns(Task.FromResult<ITenantRepository?>(A.Fake<ITenantRepository>()));
        var logger = new CapturingLogger<CkSubjectChannelLookup>();
        var lookup = new CkSubjectChannelLookup(systemContext, A.Fake<ICkCacheService>(), logger);

        Assert.Null(await lookup.FindBySubjectIdAsync(TenantId, sourceUserId, TestContext.Current.CancellationToken));

        AssertNoSubject(logger, sourceUserId);
    }

    [Fact]
    public async Task SubjectLookup_OfARuntimeIdWithoutUser_IsNotNamedBySubject()
    {
        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => repository.GetRtEntityByRtIdAsync(A<IOctoSession>._, A<RtEntityId>._))
            .Returns(Task.FromResult<RtEntity?>(null));
        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.TryFindTenantRepositoryAsync(TenantId))
            .Returns(Task.FromResult<ITenantRepository?>(repository));
        var logger = new CapturingLogger<CkSubjectChannelLookup>();
        var lookup = new CkSubjectChannelLookup(systemContext, A.Fake<ICkCacheService>(), logger);

        Assert.Null(await lookup.FindBySubjectIdAsync(TenantId, Subject, TestContext.Current.CancellationToken));

        AssertNoSubject(logger);
    }

    [Fact]
    public void CrossTenantProofRequest_OfAUser_NamesTheClient_NeverTheSubject()
    {
        var request = new CrossTenantProofRequest(TenantId, "child", CrossTenantSubjectKind.User,
            RtSecurityContext.ForUser(Subject, ["Reader"]).WithClientId("octo-studio"), null, null);

        var text = request.ToString();

        Assert.DoesNotContain(Subject, text, StringComparison.Ordinal);
        Assert.Contains("client octo-studio", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossTenantProofRequest_OfAServiceAccount_NamesTheClient_NeverTheSubject()
    {
        // A client-credentials identity: its session subject is the account's own id.
        var request = new CrossTenantProofRequest(TenantId, "child", CrossTenantSubjectKind.ServiceAccount,
            RtSecurityContext.ForUser("svc-subject-0815", ["Writer"]).WithClientId("pipeline-sa"), null, null);

        var text = request.ToString();

        Assert.DoesNotContain("svc-subject-0815", text, StringComparison.Ordinal);
        Assert.Contains("client pipeline-sa", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-an-object-id")]
    [InlineData("6600000000000000000000ee")]
    public async Task PreferredChannelResolver_BrokenBindingReference_IsNotNamedByTheUsersRuntimeId(string bindingId)
    {
        // The user's runtime id is its subject id (CkSubjectChannelLookup): the warning names only the binding.
        var user = new RtEntity(new RtCkId<CkTypeId>("System.Identity/User"), new OctoObjectId(Subject));
        user.SetAttributeValue("PreferredChannelBindingId", AttributeValueTypesDto.String, bindingId);
        var repository = A.Fake<ITenantRepository>();
        A.CallTo(() => repository.GetRtEntityByRtIdAsync(A<IOctoSession>._, A<RtEntityId>._))
            .Returns(Task.FromResult<RtEntity?>(null));
        var logger = new CapturingLogger<NoSubjectLogLineTests>();

        var binding = await PreferredChannelResolver.ResolvePreferredBindingAsync(repository, A.Fake<IOctoSession>(),
            user, logger, TenantId);

        Assert.Null(binding);
        AssertNoSubject(logger);
        Assert.Contains(logger.Lines, l => l.Contains(bindingId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AdapterEventService_FailedStore_DoesNotLogTheEventText()
    {
        var provider = A.Fake<IServiceProvider>();
        A.CallTo(() => provider.GetService(A<Type>._)).Throws(new InvalidOperationException("event store down"));
        var logger = new CapturingLogger<AdapterEventService>();

        await new AdapterEventService(provider, logger).StoreWarningEventAsync(TenantId,
            $"HTTP request denied for subject {Subject}");

        AssertNoSubject(logger);
    }

    [Fact]
    public void NotificationRecipientLabel_OfAUserWithoutEmailOrName_IsThePreference_NeverTheSubject()
    {
        var preference = new RtNotificationPreference { RtId = OctoObjectId.GenerateNewId(), SubjectId = Subject };
        var user = new SubjectChannelRecord(Subject, null, null, null, null, []);

        var label = PrepareNotificationNode.RecipientLabel(user, preference);

        Assert.DoesNotContain(Subject, label, StringComparison.Ordinal);
        Assert.Equal($"preference {preference.RtId}", label);
        Assert.Equal(label, PrepareNotificationNode.PreferenceLabel(preference));
    }

    [Fact]
    public void NotificationRecipientMissing_NamesThePreference_NeverTheSubject()
    {
        var preferenceRtId = OctoObjectId.GenerateNewId().ToString();

        var message = MeshAdapterPipelineExecutionException
            .NotificationRecipientMissing(A.Fake<INodeContext>(), "daily", preferenceRtId).Message;

        Assert.Contains(preferenceRtId, message, StringComparison.Ordinal);
        Assert.DoesNotContain(Subject, message, StringComparison.Ordinal);
    }

    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public List<string> Values { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception));
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                Values.AddRange(values.Select(v => v.Value?.ToString() ?? string.Empty));
            }
        }
    }
}
