using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Transform;

/// <summary>
///     <c>CreateUpdateInfo@1</c> with <c>generateRtId: true</c> and no <c>rtIdPath</c>, followed by
///     <c>CreateAssociationUpdate@1</c> that reads the new entity's <c>RtEntity.RtId</c> from the update: the
///     association is stored from the entity that was inserted, and a second run links its own new entity - real
///     orchestrator, real nodes, MongoDB.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public class CreateUpdateInfoGenerateRtIdIntegrationTests(PipelineExecutionFixture fixture)
    : IClassFixture<PipelineExecutionFixture>
{
    private static readonly OctoObjectId PipelineId = new("000000000000000000000081");

    private const string InsertChildOfParentPipeline = """
        transformations:
          - type: CreateUpdateInfo@1
            targetPath: $._inserts
            targetValueKind: Array
            targetValueWriteMode: Append
            updateKind: INSERT
            ckTypeId: MeshAdapterIntegrationTest/TestControl
            rtIdPath: $.parentRtId
            attributeUpdates:
              - attributeName: ControlName
                attributeValueType: String
                valuePath: $.parentName
          - type: CreateUpdateInfo@1
            targetPath: $._inserts
            targetValueKind: Array
            targetValueWriteMode: Append
            updateKind: INSERT
            ckTypeId: MeshAdapterIntegrationTest/TestControl
            generateRtId: true
            attributeUpdates:
              - attributeName: ControlName
                attributeValueType: String
                valuePath: $.childName
          - type: CreateAssociationUpdate@1
            targetPath: $._associations
            targetValueKind: Array
            updateKind: Create
            originRtIdPath: $._inserts[1].RtEntity.RtId
            originCkTypeId: MeshAdapterIntegrationTest/TestControl
            targetRtIdPath: $.parentRtId
            targetCkTypeId: MeshAdapterIntegrationTest/TestControl
            associationRoleId: System/Related
          - type: ApplyChanges@2
            entityUpdatesPath: $._inserts
            associationUpdatesPath: $._associations
        """;

    private const string ReadControlPipeline = """
        transformations:
          - type: GetRtEntitiesByType@1
            ckTypeId: MeshAdapterIntegrationTest/TestControl
            targetPath: $.controls
            fieldFilters:
              - attributePath: ControlName
                operator: Equals
                comparisonValuePath: $.name
        """;

    private const string ReadChildrenPipeline = """
        transformations:
          - type: GetAssociationTargets@1
            originRtIdPath: $.parentRtId
            originCkTypeId: MeshAdapterIntegrationTest/TestControl
            targetCkTypeId: MeshAdapterIntegrationTest/TestControl
            associationRoleId: System/Related
            graphDirection: Inbound
            targetPath: $.children
        """;

    [Fact]
    public async Task GeneratedRtIdWithoutRtIdPath_IsTheIdTheEntityIsStoredWith_AndTheAssociationLinksIt()
    {
        fixture.EnsureInitialized();
        var runTag = Guid.NewGuid().ToString("N");

        var firstRun = await InsertChildOfNewParentAsync($"first-{runTag}");
        var secondRun = await InsertChildOfNewParentAsync($"second-{runTag}");

        firstRun.ChildRtIdInOutput.Should().NotBeNullOrEmpty().And.NotBe(OctoObjectId.Empty.ToString());
        secondRun.ChildRtIdInOutput.Should().NotBe(firstRun.ChildRtIdInOutput);
        foreach (var run in new[] { firstRun, secondRun })
        {
            (await ReadStoredChildRtIdsAsync(run.ChildName)).Should().Equal(run.ChildRtIdInOutput);
            (await ReadLinkedChildRtIdsAsync(run.ParentRtId)).Should().Equal(run.ChildRtIdInOutput);
        }
    }

    private async Task<(string ParentRtId, string ChildName, string ChildRtIdInOutput)> InsertChildOfNewParentAsync(
        string name)
    {
        var parentRtId = OctoObjectId.GenerateNewId().ToString();
        var childName = $"{name}-child";
        var result = await RunAsync(InsertChildOfParentPipeline, new JsonObject
        {
            ["parentRtId"] = parentRtId, ["parentName"] = $"{name}-parent", ["childName"] = childName
        });

        var childRtIdInOutput = result["_inserts"]![1]!["RtEntity"]!["RtId"]!.GetValue<string>();
        return (parentRtId, childName, childRtIdInOutput);
    }

    private async Task<List<string>> ReadStoredChildRtIdsAsync(string childName)
    {
        var result = await RunAsync(ReadControlPipeline, new JsonObject { ["name"] = childName });
        return RtIdsOf((JsonArray)result["controls"]!["Items"]!);
    }

    private async Task<List<string>> ReadLinkedChildRtIdsAsync(string parentRtId)
    {
        var result = await RunAsync(ReadChildrenPipeline, new JsonObject { ["parentRtId"] = parentRtId });
        var resultsPerOrigin = result["children"] as JsonArray ?? [];
        return resultsPerOrigin.SelectMany(origin => RtIdsOf((JsonArray)origin!["Items"]!)).ToList();
    }

    private static List<string> RtIdsOf(JsonArray entities) =>
        entities.Select(entity => entity!["RtId"]!.GetValue<string>()).ToList();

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
