using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using FluentAssertions;
using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Load;

/// <summary>
///     The engine's released-document lock behind real pipelines (real orchestrator, real nodes, MongoDB): a
///     <c>MeshAdapterIntegrationTest/ReleasedTestInvoice</c> is released at <c>ReleasedTestStatus = Released</c> by the
///     range <c>ReleasedTestInvoiceNumber</c>. An update or delete through <c>ApplyChanges@1</c> (system session) and
///     <c>ApplyChanges@2</c> (the default caller identity and <c>identity: System</c>) fails the execution with
///     <see cref="ReleasedDocumentWriteRefusedException" />, code <c>RELEASED_DOCUMENT_LOCKED</c>, and the document stays
///     as it was; the same pipelines change and delete a draft. The identity modes Caller and ServiceAccount of
///     <c>ApplyChanges@2</c> are covered with fakes in <c>ApplyChangesReleasedDocumentRefusalTests</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public class ReleasedDocumentLockPipelineTests(PipelineExecutionFixture fixture)
    : IClassFixture<PipelineExecutionFixture>
{
    private const string InvoiceType = "MeshAdapterIntegrationTest/ReleasedTestInvoice";
    private const string SpecialInvoiceType = "MeshAdapterIntegrationTest/ReleasedTestSpecialInvoice";
    private const string Range = "ReleasedTestInvoiceNumber";
    private static readonly OctoObjectId PipelineId = new("000000000000000000000081");
    private static readonly SemaphoreSlim RangeLock = new(1, 1);
    private static bool _rangeStored;

    private const string InsertPipeline = """
        transformations:
          - type: CreateUpdateInfo@1
            targetPath: $._inserts
            targetValueKind: Array
            updateKind: INSERT
            ckTypeId: MeshAdapterIntegrationTest/ReleasedTestInvoice
            rtIdPath: $.rtId
            attributeUpdates:
              - attributeName: ReleasedTestTitle
                attributeValueType: String
                valuePath: $.title
              - attributeName: ReleasedTestStatus
                attributeValueType: String
                valuePath: $.status
          - type: ApplyChanges@2
            entityUpdatesPath: $._inserts
        """;

    private const string ReadPipeline = """
        transformations:
          - type: GetRtEntitiesByType@1
            ckTypeId: MeshAdapterIntegrationTest/ReleasedTestInvoice
            targetPath: $.invoices
            fieldFilters:
              - attributePath: ReleasedTestTitle
                operator: Equals
                comparisonValuePath: $.title
        """;

    public static TheoryData<string, string> WritePaths => new()
    {
        { "ApplyChanges@1", "UPDATE" },
        { "ApplyChanges@1", "DELETE" },
        { "ApplyChanges@2", "UPDATE" },
        { "ApplyChanges@2", "DELETE" },
        { "ApplyChanges@2 System", "UPDATE" },
        { "ApplyChanges@2 System", "DELETE" }
    };

    private static string WritePipeline(string node, string updateKind)
    {
        var apply = node switch
        {
            "ApplyChanges@1" => "- type: ApplyChanges@1\n    path: $._writes",
            "ApplyChanges@2 System" => "- type: ApplyChanges@2\n    entityUpdatesPath: $._writes\n    identity: System",
            _ => "- type: ApplyChanges@2\n    entityUpdatesPath: $._writes"
        };
        var attributes = updateKind == "DELETE"
            ? ""
            : """

                attributeUpdates:
                  - attributeName: ReleasedTestTitle
                    attributeValueType: String
                    valuePath: $.newTitle
            """;
        return $"""
            transformations:
              - type: CreateUpdateInfo@1
                targetPath: $._writes
                targetValueKind: Array
                updateKind: {updateKind}
                ckTypeId: {InvoiceType}
                rtIdPath: $.rtId{attributes}
              {apply}
            """;
    }

    [Theory]
    [MemberData(nameof(WritePaths))]
    public async Task WriteToAReleasedDocument_FailsTheExecution_WithTheEngineCode(string node, string updateKind)
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Released");
        var before = await ReadAsync(title);
        before!.ToJsonString().Should().Contain("RTI-", "a released document gets its number");

        var act = () => RunAsync(WritePipeline(node, updateKind),
            new JsonObject { ["rtId"] = rtId, ["newTitle"] = $"{title}-changed" });

        var failure = (await act.Should().ThrowAsync<Exception>()).Which;
        ReleasedDocumentWriteRefusedException? refused = null;
        for (var current = failure; current != null && refused == null; current = current.InnerException)
        {
            refused = current as ReleasedDocumentWriteRefusedException;
        }

        refused.Should().NotBeNull($"the failure was: {failure}");
        refused!.ErrorCode.Should().Be("RELEASED_DOCUMENT_LOCKED");
        refused.Message.Should().Contain("RELEASED_DOCUMENT_LOCKED: ").And.Contain(rtId).And.Contain(" 168 ");
        (await ReadAsync(title))!.ToJsonString().Should().Be(before.ToJsonString(), "nothing was written");
    }

    [Theory]
    [MemberData(nameof(WritePaths))]
    public async Task WriteToADraft_Succeeds(string node, string updateKind)
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft");

        await RunAsync(WritePipeline(node, updateKind),
            new JsonObject { ["rtId"] = rtId, ["newTitle"] = $"{title}-changed" });

        (await ReadAsync(title)).Should().BeNull();
        if (updateKind == "UPDATE")
        {
            (await ReadAsync($"{title}-changed")).Should().NotBeNull();
        }
    }

    /// <summary>
    ///     One batch that deletes a draft and then releases it would release and number a document that was to be deleted.
    /// </summary>
    [Fact]
    public async Task DeleteThenRelease_OfADraftInOneBatch_FailsWithTheCode_AndConsumesNoNumber()
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft");
        var before = await ReadAsync(title);
        var counter = await ReadCounterAsync();

        var act = () => RunAsync(BatchPipeline(DeleteStep, ReleaseStep), new JsonObject { ["rtId"] = rtId });

        var refused = Find<ApplyChangesDeleteThenUpdateException>((await act.Should().ThrowAsync<Exception>()).Which);
        refused.Code.Should().Be("APPLY_CHANGES_DELETE_THEN_UPDATE");
        refused.Message.Should().Contain($"{InvoiceType}@{rtId}");
        (await ReadAsync(title))!.ToJsonString().Should().Be(before!.ToJsonString(), "nothing was written");
        (await ReadCounterAsync()).Should().Be(counter, "no number was consumed");
    }

    [Fact]
    public async Task ReleaseThenDelete_OfADraftInOneBatch_DeletesIt_AndConsumesNoNumber()
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft");
        var counter = await ReadCounterAsync();

        await RunAsync(BatchPipeline(ReleaseStep, DeleteStep), new JsonObject { ["rtId"] = rtId });

        (await ReadAsync(title)).Should().BeNull();
        (await ReadCounterAsync()).Should().Be(counter, "the delete wins");
    }

    public static TheoryData<string, string> TwoTypesOfOneCollection => new()
    {
        { InvoiceType, SpecialInvoiceType },
        { SpecialInvoiceType, InvoiceType }
    };

    /// <summary>One document of the derived type, named by its base type in one change and by its own in the other.</summary>
    [Theory]
    [MemberData(nameof(TwoTypesOfOneCollection))]
    public async Task DeleteThenRelease_NamingTwoTypesOfOneCollection_FailsWithTheCode_AndConsumesNoNumber(
        string deletedAs, string releasedAs)
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft", SpecialInvoiceType);
        var before = await ReadAsync(title);
        var counter = await ReadCounterAsync();

        var act = () => RunAsync(BatchPipeline(As(DeleteStep, deletedAs), As(ReleaseStep, releasedAs)),
            new JsonObject { ["rtId"] = rtId });

        var refused = Find<ApplyChangesDeleteThenUpdateException>((await act.Should().ThrowAsync<Exception>()).Which);
        refused.Message.Should().Contain($"{deletedAs}@{rtId}");
        (await ReadAsync(title))!.ToJsonString().Should().Be(before!.ToJsonString(), "nothing was written");
        (await ReadCounterAsync()).Should().Be(counter, "no number was consumed");
    }

    [Theory]
    [MemberData(nameof(TwoTypesOfOneCollection))]
    public async Task ReleaseThenDelete_NamingTwoTypesOfOneCollection_DeletesIt_AndConsumesNoNumber(
        string releasedAs, string deletedAs)
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft", SpecialInvoiceType);
        var counter = await ReadCounterAsync();

        await RunAsync(BatchPipeline(As(ReleaseStep, releasedAs), As(DeleteStep, deletedAs)),
            new JsonObject { ["rtId"] = rtId });

        (await ReadAsync(title)).Should().BeNull();
        (await ReadCounterAsync()).Should().Be(counter, "the delete wins");
    }

    /// <summary>
    ///     The delete names a type the stored document is not. This run writes as system, where the engine deletes by
    ///     collection and RtId, so the release before it is not lost silently. (For a caller the engine refuses such a
    ///     delete as not found, and with it the whole batch.)
    /// </summary>
    [Fact]
    public async Task ReleaseThenDelete_NamingATypeTheDocumentIsNot_AsSystem_DeletesIt_AndConsumesNoNumber()
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft");
        var counter = await ReadCounterAsync();

        await RunAsync(BatchPipeline(ReleaseStep, As(DeleteStep, SpecialInvoiceType)),
            new JsonObject { ["rtId"] = rtId });

        (await ReadAsync(title)).Should().BeNull();
        (await ReadCounterAsync()).Should().Be(counter, "the delete wins");
    }

    /// <summary>
    ///     A delete archives the entity, so its RtId stays taken: an insert of the same RtId in the same batch fails on
    ///     the duplicate key and the delete is rolled back with it.
    /// </summary>
    [Fact]
    public async Task DeleteThenInsert_OfOneRtIdInOneBatch_FailsOnTheDuplicateKey_AndKeepsTheEntity()
    {
        fixture.EnsureInitialized();
        var (rtId, title) = await InsertAsync("Draft");
        var before = await ReadAsync(title);

        var act = () => RunAsync(BatchPipeline(DeleteStep, InsertStep), new JsonObject { ["rtId"] = rtId });

        var failure = (await act.Should().ThrowAsync<Exception>()).Which;
        failure.ToString().Should().Contain("E11000");
        (await ReadAsync(title))!.ToJsonString().Should().Be(before!.ToJsonString(), "the batch was rolled back");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private const string DeleteStep = """
          - type: CreateUpdateInfo@1
            targetPath: $._batch
            targetValueKind: Array
            targetValueWriteMode: Append
            updateKind: DELETE
            ckTypeId: MeshAdapterIntegrationTest/ReleasedTestInvoice
            rtIdPath: $.rtId
        """;

    private const string ReleaseStep = """
          - type: CreateUpdateInfo@1
            targetPath: $._batch
            targetValueKind: Array
            targetValueWriteMode: Append
            updateKind: UPDATE
            ckTypeId: MeshAdapterIntegrationTest/ReleasedTestInvoice
            rtIdPath: $.rtId
            attributeUpdates:
              - attributeName: ReleasedTestStatus
                attributeValueType: String
                value: Released
        """;

    private const string InsertStep = """
          - type: CreateUpdateInfo@1
            targetPath: $._batch
            targetValueKind: Array
            targetValueWriteMode: Append
            updateKind: INSERT
            ckTypeId: MeshAdapterIntegrationTest/ReleasedTestInvoice
            rtIdPath: $.rtId
            attributeUpdates:
              - attributeName: ReleasedTestTitle
                attributeValueType: String
                value: again
              - attributeName: ReleasedTestStatus
                attributeValueType: String
                value: Draft
        """;

    private static string As(string step, string ckTypeId) => step.Replace(InvoiceType, ckTypeId);

    private static string BatchPipeline(params string[] steps) =>
        $"transformations:\n{string.Join("\n", steps)}\n  - type: ApplyChanges@2\n    entityUpdatesPath: $._batch\n";

    private static TException Find<TException>(Exception failure) where TException : Exception
    {
        for (var current = failure; current != null; current = current.InnerException)
        {
            if (current is TException found)
            {
                return found;
            }
        }

        throw new InvalidOperationException($"No {typeof(TException).Name} in: {failure}");
    }

    private async Task<long> ReadCounterAsync()
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        using var session = await repository.GetSessionAsync();
        var ranges = await repository.GetRtEntitiesByTypeAsync<RtAutoIncrement>(session, RtEntityQueryOptions.Create());
        return Convert.ToInt64(ranges.Items.Single(r => r.RtWellKnownName == Range).CurrentValue);
    }

    private async Task<(string RtId, string Title)> InsertAsync(string status, string ckTypeId = InvoiceType)
    {
        await EnsureRangeAsync();
        var rtId = OctoObjectId.GenerateNewId().ToString();
        var title = $"rd-{Guid.NewGuid():N}";
        await RunAsync(As(InsertPipeline, ckTypeId),
            new JsonObject { ["rtId"] = rtId, ["title"] = title, ["status"] = status });
        return (rtId, title);
    }

    /// <summary>The range with its release configuration, stored once per test run.</summary>
    private async Task EnsureRangeAsync()
    {
        await RangeLock.WaitAsync();
        try
        {
            if (_rangeStored)
            {
                return;
            }

            var repository = fixture.GetSystemContext().GetSystemTenantRepository();
            using var session = await repository.GetSessionAsync();
            session.StartTransaction();
            var range = await repository.CreateTransientRtEntityAsync<RtAutoIncrement>();
            range.RtWellKnownName = Range;
            range.CurrentValue = 0;
            range.End = 99999;
            range.Format = "RTI-{0:D5}";
            range.Release = new RtNumberRangeReleaseRecord
            {
                StateAttribute = "ReleasedTestStatus",
                ReleasedValues = new AttributeStringValueList(["Released"])
            };
            await repository.InsertOneRtEntityAsync(session, range);
            await session.CommitTransactionAsync();
            _rangeStored = true;
        }
        finally
        {
            RangeLock.Release();
        }
    }

    private async Task<JsonNode?> ReadAsync(string title)
    {
        var result = await RunAsync(ReadPipeline, new JsonObject { ["title"] = title });
        var items = (JsonArray)result["invoices"]!["Items"]!;
        return items.Count == 0 ? null : items.Single();
    }

    private async Task<JsonObject> RunAsync(string yaml, JsonObject input)
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(fixture.GetService<ICkCacheService>());

        var globalConfig = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => globalConfig.GetNames()).Returns(Enumerable.Empty<string>());
        A.CallTo(() => globalConfig.IsDefined(A<string>._)).Returns(false);
        IMeshEtlContext etlContext = new MeshEtlContext(repository.TenantId, repository, PipelineId, Guid.NewGuid(),
            new RtEntityId("System/RtDataPipeline", PipelineId), DateTime.UtcNow, null, globalConfig,
            new Dictionary<string, object?>());

        var serializer = fixture.GetService<IPipelineConfigurationSerializer>();
        var definition = await serializer.DeserializeAsync(yaml);
        var orchestrator = fixture.GetService<IEtlDataOrchestrator>();

        var result = await orchestrator.ExecutePipelineAsync(definition, etlContext, value: input);
        return (JsonObject)(result as JsonNode ?? JsonSerializer.SerializeToNode(result))!;
    }
}
