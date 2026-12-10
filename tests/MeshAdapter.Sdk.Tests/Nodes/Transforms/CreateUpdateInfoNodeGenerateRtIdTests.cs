using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.MeshAdapter.Nodes;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Transforms;

/// <summary>
/// <c>generateRtId: true</c> gives an insert its runtime id in the node itself, with and without <c>rtIdPath</c>, so
/// a later node that reads <c>RtEntity.RtId</c> of the update sees the id the entity is stored with.
/// </summary>
public class CreateUpdateInfoNodeGenerateRtIdTests
{
    private const string TestTenantId = "test-tenant";
    private const string TargetPath = "$.result";
    private static readonly RtCkId<CkTypeId> TestRtCkTypeId = new("TestModel/TestType");

    [Fact]
    public async Task Insert_GenerateRtIdWithoutRtIdPath_CarriesAGeneratedRtId()
    {
        var config = CreateConfiguration(UpdateKind.Insert, generateRtId: true, rtIdPath: null);

        var (update, logger) = await RunAsync(config, new JsonObject { ["name"] = "child" });

        Assert.NotNull(update);
        Assert.NotEqual(OctoObjectId.Empty, update!.RtEntity!.RtId);
        Assert.Equal(TestRtCkTypeId, update.RtEntity.CkTypeId);
        A.CallTo(() => logger.Error(A<string>._, A<string>._, A<string>._, A<object[]>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Insert_GenerateRtIdWithoutRtIdPath_GivesEveryExecutionItsOwnRtId()
    {
        var config = CreateConfiguration(UpdateKind.Insert, generateRtId: true, rtIdPath: null);

        var (firstUpdate, _) = await RunAsync(config, new JsonObject { ["name"] = "first" });
        var (secondUpdate, _) = await RunAsync(config, new JsonObject { ["name"] = "second" });

        Assert.NotEqual(firstUpdate!.RtEntity!.RtId, secondUpdate!.RtEntity!.RtId);
    }

    [Fact]
    public async Task Insert_GenerateRtIdWithRtIdPathWithoutValue_CarriesAGeneratedRtId()
    {
        var config = CreateConfiguration(UpdateKind.Insert, generateRtId: true, rtIdPath: "$.rtId");

        var (update, _) = await RunAsync(config, new JsonObject { ["name"] = "child" });

        Assert.NotEqual(OctoObjectId.Empty, update!.RtEntity!.RtId);
    }

    [Fact]
    public async Task Insert_GenerateRtIdWithRtIdPathWithValue_KeepsTheGivenRtId()
    {
        var givenRtId = OctoObjectId.GenerateNewId();
        var config = CreateConfiguration(UpdateKind.Insert, generateRtId: true, rtIdPath: "$.rtId");

        var (update, _) = await RunAsync(config,
            new JsonObject { ["name"] = "child", ["rtId"] = givenRtId.ToString() });

        Assert.Equal(givenRtId, update!.RtEntity!.RtId);
    }

    [Fact]
    public async Task Insert_WithoutGenerateRtIdAndWithoutRtIdPath_LeavesTheRtIdToTheEngine()
    {
        var config = CreateConfiguration(UpdateKind.Insert, generateRtId: false, rtIdPath: null);

        var (update, _) = await RunAsync(config, new JsonObject { ["name"] = "child" });

        Assert.Equal(OctoObjectId.Empty, update!.RtEntity!.RtId);
    }

    [Theory]
    [InlineData(UpdateKind.Update)]
    [InlineData(UpdateKind.Delete)]
    public async Task UpdateOrDelete_GenerateRtIdWithoutRtIdPath_StillNeedsAnRtId(UpdateKind updateKind)
    {
        var config = CreateConfiguration(updateKind, generateRtId: true, rtIdPath: null);

        var (update, logger) = await RunAsync(config, new JsonObject { ["name"] = "child" });

        Assert.Null(update);
        A.CallTo(() => logger.Error(A<string>._, A<string>._, A<string>.That.Contains("RtId is not set"),
            A<object[]>._)).MustHaveHappenedOnceExactly();
    }

    private static CreateUpdateInfoNodeConfiguration CreateConfiguration(UpdateKind updateKind, bool generateRtId,
        string? rtIdPath) => new()
    {
        UpdateKind = updateKind,
        GenerateRtId = generateRtId,
        RtIdPath = rtIdPath,
        CkTypeId = TestRtCkTypeId,
        TargetPath = TargetPath,
        AttributeUpdates = new List<AttributeUpdateConfiguration>
        {
            new() { AttributeName = "Name", AttributeValueType = AttributeValueTypesDto.String, ValuePath = "$.name" }
        }
    };

    private static async Task<(EntityUpdateInfo<RtEntity>? Update, IPipelineLogger Logger)> RunAsync(
        CreateUpdateInfoNodeConfiguration config, JsonNode testData)
    {
        var meshEtlContext = A.Fake<IMeshEtlContext>();
        A.CallTo(() => meshEtlContext.Properties).Returns(new Dictionary<string, object?>());
        A.CallTo(() => meshEtlContext.TenantId).Returns(TestTenantId);

        IDataContext realDataContext = new DataContextImpl(JsonDocument.Parse(testData.ToJsonString()));
        var dataContext = A.Fake<IDataContext>(options => options.Wrapping(realDataContext));
        var logger = A.Fake<IPipelineLogger>();
        var rootNodeContext = NodeContext.CreateRootNodeContext(new ServiceCollection().BuildServiceProvider(),
            logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("CreateUpdateInfo", 0, config, dataContext);

        var ckCacheService = A.Fake<ICkCacheService>();
        SetupCacheForStringAttribute(ckCacheService, "Name");

        EntityUpdateInfo<RtEntity>? capturedUpdate = null;
        A.CallTo(() => dataContext.Set(TargetPath, A<EntityUpdateInfo<RtEntity>?>._, A<DocumentModes>._,
                A<ValueKinds>._, A<TargetValueWriteModes>._))
            .Invokes((string _, EntityUpdateInfo<RtEntity>? update, DocumentModes _, ValueKinds _,
                TargetValueWriteModes _) => capturedUpdate = update);

        var node = new CreateUpdateInfoNode(A.Fake<NodeDelegate>(), meshEtlContext, ckCacheService);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        return (capturedUpdate, logger);
    }

    private static void SetupCacheForStringAttribute(ICkCacheService ckCacheService, string attributeName)
    {
        var attributeId = new CkId<CkAttributeId>("TestModel", new CkAttributeId(attributeName));
        var attributeGraph = new CkTypeAttributeGraph(ckAttributeId: attributeId, attributeName: attributeName,
            autoCompleteValues: null, valueType: AttributeValueTypesDto.String, valueCkRecordId: null,
            valueCkEnumId: null, autoIncrementReference: null, metaData: null, defaultValues: null,
            isOptional: true, description: null);

        var ckTypeGraph = new CkTypeGraph(ckTypeId: new CkId<CkTypeId>("TestModel", new CkTypeId("TestType")),
            isAbstract: false, isFinal: false, isCollectionRoot: false, baseTypes: [],
            derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null, derivedTypes: [],
            definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [attributeId] = attributeGraph },
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: string.Empty,
            enableChangeStreamPreAndPostImages: false);

        A.CallTo(() => ckCacheService.TryGetRtCkType(TestTenantId, A<RtCkId<CkTypeId>>._, out ckTypeGraph!))
            .Returns(true)
            .AssignsOutAndRefParameters(ckTypeGraph);
    }
}
