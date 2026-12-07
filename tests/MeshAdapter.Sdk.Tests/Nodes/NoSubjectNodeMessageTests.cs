using System.Collections;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using MeshAdapter.Sdk.Tests.Services.HttpRequests;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Extract;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;

namespace MeshAdapter.Sdk.Tests.Nodes;

/// <summary>
///     AB#10636: the pipeline node messages (Info/Warning, which reach the adapter log and the debugger) never name a
///     subject (<c>sub</c>, a user's runtime id). One test per node message that named it before: every warning and the
///     resolved line of <c>ResolveNotificationChannel@1</c>, the written line of <c>WriteVerifiedCaller@1</c>, and the
///     takeover warning and event of <c>CommitNotificationState@1</c>, whose recipient label is the one of
///     <c>PrepareNotification@1</c>.
/// </summary>
public class NoSubjectNodeMessageTests : SessionNodeTestBase
{
    private const string TenantId = "acme";
    private const string Subject = "6600000000000000000000ff";
    private const string PreferenceRtId = "670000000000000000009999";

    public NoSubjectNodeMessageTests()
    {
        A.CallTo(() => EtlContext.TenantId).Returns(TenantId);
    }

    /// <summary>Every argument of every call the node made on the pipeline logger, flattened to text.</summary>
    private static List<string> LoggedTexts(IPipelineLogger logger)
    {
        var texts = new List<string>();
        foreach (var call in Fake.GetCalls(logger))
        {
            foreach (var argument in call.Arguments)
            {
                Flatten(argument, texts);
            }
        }

        return texts;
    }

    private static void Flatten(object? value, List<string> texts)
    {
        switch (value)
        {
            case null:
                return;
            case string s:
                texts.Add(s);
                return;
            case IEnumerable items:
                foreach (var item in items)
                {
                    Flatten(item, texts);
                }

                return;
            default:
                texts.Add(value.ToString() ?? string.Empty);
                return;
        }
    }

    private static void AssertNoSubject(IReadOnlyCollection<string> texts)
    {
        Assert.NotEmpty(texts);
        Assert.All(texts, t => Assert.DoesNotContain(Subject, t, StringComparison.Ordinal));
    }

    private static SubjectChannelIdentifier Phone(string value, string rtId, DateTime? verifiedAt = null) =>
        new(ChannelIdentifierKind.PhoneNumber, value, rtId, null, verifiedAt);

    public static TheoryData<string> ResolveNotificationChannelCases =>
    [
        "unresolved", "resolved", "danglingBinding", "unmappedBindingKind", "unknownLegacyPreference",
        "legacyPreferenceWithoutBinding", "legacyPreferenceWithSeveralBindings"
    ];

    [Theory]
    [MemberData(nameof(ResolveNotificationChannelCases))]
    public async Task ResolveNotificationChannel_Messages_NeverNameTheSubject(string scenario)
    {
        var record = scenario switch
        {
            "unresolved" => null,
            "resolved" => new SubjectChannelRecord(Subject, "u@example.com", "u", null, null, []),
            "danglingBinding" => new SubjectChannelRecord(Subject, "u@example.com", "u", "gone", null,
                [Phone("+43660111", "b1")]),
            "unmappedBindingKind" => new SubjectChannelRecord(Subject, "u@example.com", "u", "b9", null,
                [new SubjectChannelIdentifier((ChannelIdentifierKind)99, "x", "b9")]),
            "unknownLegacyPreference" => new SubjectChannelRecord(Subject, "u@example.com", "u", null, "FAX", []),
            "legacyPreferenceWithoutBinding" => new SubjectChannelRecord(Subject, "u@example.com", "u", null,
                "SIGNAL", []),
            "legacyPreferenceWithSeveralBindings" => new SubjectChannelRecord(Subject, "u@example.com", "u", null,
                "SIGNAL",
                [Phone("+43660111", "b1", DateTime.UtcNow.AddDays(-2)), Phone("+43660222", "b2", DateTime.UtcNow)]),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var lookup = A.Fake<ISubjectChannelLookup>();
        A.CallTo(() => lookup.FindBySubjectIdAsync(TenantId, Subject, A<CancellationToken>._)).Returns(record);

        var config = new ResolveNotificationChannelNodeConfiguration { SubjectId = Subject };
        var (dataContext, nodeContext, next, logger) =
            PrepareTestWithLogger<ResolveNotificationChannelNodeConfiguration>(config);

        await new ResolveNotificationChannelNode(next, EtlContext, lookup).ProcessObjectAsync(dataContext, nodeContext);

        VerifyNextCalled(next, dataContext, nodeContext);
        AssertNoSubject(LoggedTexts(logger));
    }

    [Fact]
    public async Task WriteVerifiedCaller_WrittenLine_NeverNamesTheSubject()
    {
        A.CallTo(() => EtlContext.VerifiedPrincipal)
            .Returns(new VerifiedPrincipal(Subject, TenantId, "u@example.com", "u", ["Reader"]));
        var (dataContext, nodeContext, next, logger) =
            PrepareTestWithLogger<WriteVerifiedCallerNodeConfiguration>(new WriteVerifiedCallerNodeConfiguration());

        await new WriteVerifiedCallerNode(next, EtlContext).ProcessObjectAsync(dataContext, nodeContext);

        VerifyNextCalled(next, dataContext, nodeContext);
        AssertNoSubject(LoggedTexts(logger));
    }

    [Theory]
    [InlineData("u@example.com", "Jane", "u@example.com")]
    [InlineData(null, "Jane", "Jane")]
    [InlineData(null, null, "preference " + PreferenceRtId)]
    [InlineData("unknown user", null, "preference " + PreferenceRtId)]
    public async Task CommitNotificationState_TakeoverWarningAndEvent_NameTheRecipientLabel_NeverTheSubject(
        string? email, string? name, string expectedLabel)
    {
        // The lease is gone (the store reads no state), so another run took over: the node warns and writes an event.
        GivenSystemSessionIsExpected();
        var noState = A.Fake<IMultipleOriginResultSet<RtNotificationDeliveryState>>();
        A.CallTo(() => noState.Values).Returns(new List<IResultSet<RtNotificationDeliveryState>>());
        A.CallTo(() => TenantRepository.GetRtAssociationTargetsAsync<RtNotificationPreference, RtNotificationDeliveryState>(
                A<IOctoSession>._, A<IEnumerable<OctoObjectId>>._, A<RtCkId<CkAssociationRoleId>>._,
                A<GraphDirections>._, A<IReadOnlyList<OctoObjectId>?>._, A<RtEntityQueryOptions>._, A<int?>._,
                A<int?>._))
            .Returns(Task.FromResult(noState));

        var user = email == "unknown user" ? null : new SubjectChannelRecord(Subject, email, name, null, null, []);
        var lookup = A.Fake<ISubjectChannelLookup>();
        A.CallTo(() => lookup.FindBySubjectIdAsync(TenantId, Subject, A<CancellationToken>._)).Returns(user);

        const string dataPath = "$.notification";
        var config = new CommitNotificationStateNodeConfiguration { Path = dataPath };
        var (dataContext, nodeContext, next, logger) =
            PrepareTestWithLogger<CommitNotificationStateNodeConfiguration>(config);
        var prepared = new PreparedNotification(PreferenceRtId, "670000000000000000008888", Subject, "Subject", "Body",
            "Html", 2, DateTime.UtcNow, [], "000000000000000000000003", true, DateTime.UtcNow);
        PreparedNotification? ignored;
        A.CallTo(() => dataContext.TryGet(dataPath, out ignored)).Returns(true).AssignsOutAndRefParameters(prepared);
        var events = new RecordingAdapterEventService();

        await new CommitNotificationStateNode(next, EtlContext, events, lookup).ProcessObjectAsync(dataContext,
            nodeContext);

        VerifyNextCalled(next, dataContext, nodeContext);
        var warning = Assert.Single(events.Events).Message;
        Assert.DoesNotContain(Subject, warning, StringComparison.Ordinal);
        Assert.Contains($"recipient {expectedLabel} ", warning, StringComparison.Ordinal);
        // One recipient, one label: the commit names it exactly as PrepareNotification@1 does.
        Assert.Equal(expectedLabel, PrepareNotificationNode.RecipientLabel(user, PreferenceRtId));
        var texts = LoggedTexts(logger);
        AssertNoSubject(texts);
        Assert.Contains(texts, t => t.Contains("another run took over", StringComparison.Ordinal));
    }
}
