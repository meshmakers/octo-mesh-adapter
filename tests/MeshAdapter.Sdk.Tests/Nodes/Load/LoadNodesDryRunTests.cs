using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using MeshAdapter.Sdk.Tests.Services.HttpRequests;
using System.Text.Json.Nodes;
using MeshAdapter.Sdk.Tests.Helpers;
using FakeItEasy;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Load;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Load;

/// <summary>
/// Smoke tests pinning the M4-B.2 contract for the SDK-shipped Load nodes:
/// when <see cref="IPipelineExecutionMode.IsDryRun"/> is true, the node MUST
/// suppress its real side effect, record the would-be payload via
/// <see cref="INodeContext.RecordDryRunIntent"/>, and forward to <c>next</c>.
///
/// Per-node payload schema is the contract surface for the agent; key fields
/// are pinned individually so a future contributor's "small cleanup" can't
/// silently drop a field the agent relies on. A representative sink shape
/// from each cluster (MongoDB / CrateDB) is exercised; the catalog pin
/// guards the rest.
/// </summary>
public class LoadNodesDryRunTests : SessionNodeTestBase
{
    private static readonly IPipelineExecutionMode DryRunOn =
        new DefaultPipelineExecutionMode { IsDryRun = true };

    [Fact]
    public async Task ApplyChangesNode_DryRun_RecordsIntentAndSkipsMongoWrite()
    {
        const string dataPath = "$.updateInfos";
        var recorder = new RecordingDebugger();
        var config = new ApplyChangesNodeConfiguration { Path = dataPath };
        var (dataContext, nodeContext, next) = BuildContext(config, recorder);

        var data = new List<EntityUpdateInfo<RtEntity>>
        {
            EntityUpdateInfo<RtEntity>.CreateInsert(
                new RtCkId<CkTypeId>("Test/Type"),
                new RtEntity(new RtCkId<CkTypeId>("Test/Type"), new OctoObjectId("000000000000000000000001")))
        };
        A.CallTo(() => dataContext.Get<List<EntityUpdateInfo<RtEntity>>>(dataPath)).Returns(data);

        var node = new ApplyChangesNode(next, EtlContext, MeshAdapter.Sdk.Tests.Helpers.ReplacedCreateTestSupport.LoadedCacheWithoutReplacedTypes());
        await node.ProcessObjectAsync(dataContext, nodeContext);

        AssertNoSessionOpened();
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();

        var intent = Assert.Single(recorder.Intents,
            i => i.NodeTypeName == DryRunHonouredLoadNodes.ApplyChanges);
        Assert.NotNull(intent.IntentData);
        Assert.Equal(dataPath, intent.IntentData!["path"]!.GetValue<string>());
        Assert.Equal(1, intent.IntentData["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task SaveStreamDataInArchive_DryRun_RecordsIntentAndSkipsCrateDbInsert()
    {
        const string dataPath = "$.data";
        const string archiveRtId = "000000000000000000000099";
        var recorder = new RecordingDebugger();
        // ISystemContext must never be touched on the dry-run short-circuit; FakeItEasy
        // throws on any unconfigured call, so a non-configured fake catches it.
        var systemContext = A.Fake<ISystemContext>();

        var config = new SaveStreamDataInArchiveNodeConfiguration
        {
            Path = dataPath,
            ArchiveRtId = archiveRtId
        };
        var (dataContext, nodeContext, next) = BuildContext(config, recorder);

        var data = new List<EntityUpdateInfo<RtEntity>>();
        A.CallTo(() => dataContext.Get<List<EntityUpdateInfo<RtEntity>>>(dataPath)).Returns(data);

        var nodeType = typeof(SaveStreamDataInArchiveNode);
        var ctor = nodeType.GetConstructors().Single();
        var node = (IPipelineNode)ctor.Invoke(new object[] { next, EtlContext, systemContext });
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => systemContext.FindTenantContextAsync(A<string>._)).MustNotHaveHappened();
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();

        var intent = Assert.Single(recorder.Intents,
            i => i.NodeTypeName == DryRunHonouredLoadNodes.SaveStreamDataInArchive);
        Assert.Equal(archiveRtId, intent.IntentData!["archiveRtId"]!.GetValue<string>());
        Assert.Equal(0, intent.IntentData["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task SftpDeleteNode_DryRun_RecordsIntentAndDeletesNothing()
    {
        const string serverConfig = "LkvSftp";
        const string remotePath = "/out/AR00001.TXT";
        var recorder = new RecordingDebugger();
        var etlContext = A.Fake<IMeshEtlContext>();
        var globalConfiguration = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => etlContext.GlobalConfiguration).Returns(globalConfiguration);
        A.CallTo(() => globalConfiguration.IsDefined(serverConfig)).Returns(true);
        A.CallTo(() => globalConfiguration.GetValue<SftpServerSettings>(serverConfig))
            .Returns(new SftpServerSettings { Host = "sftp.example.com", Username = "user", Password = "secret" });
        // Left unconfigured on purpose: the dry-run branch must not reach it at all, which the
        // assertion below states.
        var sessionFactory = A.Fake<ISftpSessionFactory>();

        var config = new SftpDeleteNodeConfiguration
        {
            ServerConfiguration = serverConfig,
            RemotePath = remotePath
        };
        var (dataContext, nodeContext, next) = BuildContext(config, recorder);

        var node = new SftpDeleteNode(next, etlContext, sessionFactory);
        await node.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => sessionFactory.ConnectAsync(A<SftpServerSettings>._, A<string>._, A<IMeshEtlContext>._,
            A<INodeContext>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();

        var intent = Assert.Single(recorder.Intents,
            i => i.NodeTypeName == DryRunHonouredLoadNodes.SftpDelete);
        Assert.NotNull(intent.IntentData);
        Assert.Equal(remotePath, intent.IntentData!["remotePath"]!.GetValue<string>());
        Assert.Equal("sftp.example.com", intent.IntentData["host"]!.GetValue<string>());
        Assert.Equal("Fail", intent.IntentData["onMissingFile"]!.GetValue<string>());
    }

    [Fact]
    public async Task DryRunOff_ApplyChangesNode_StillWritesToMongo()
    {
        const string dataPath = "$.updateInfos";

        // AB#5028 — ApplyChanges@1 stays SYSTEM: it is the frozen, deprecated twin of @2.
        GivenSystemSessionIsExpected();

        var config = new ApplyChangesNodeConfiguration { Path = dataPath };
        var (dataContext, nodeContext, next) = BuildContext(config, debugger: null, executionMode: null);

        var data = new List<EntityUpdateInfo<RtEntity>>
        {
            EntityUpdateInfo<RtEntity>.CreateInsert(
                new RtCkId<CkTypeId>("Test/Type"),
                new RtEntity(new RtCkId<CkTypeId>("Test/Type"), new OctoObjectId("000000000000000000000001")))
        };
        A.CallTo(() => dataContext.Get<List<EntityUpdateInfo<RtEntity>>>(dataPath)).Returns(data);

        var node = new ApplyChangesNode(next, EtlContext, MeshAdapter.Sdk.Tests.Helpers.ReplacedCreateTestSupport.LoadedCacheWithoutReplacedTypes());
        await node.ProcessObjectAsync(dataContext, nodeContext);

        AssertSystemSessionOpened();
        A.CallTo(() => Session.StartTransaction()).MustHaveHappenedOnceOrMore();
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public void DryRunHonouredLoadNodes_ContainsAllRetrofittedNodeTypes()
    {
        // Pin the catalog set so a deletion is loud, not silent. The MCP tool's
        // LoadNodesNotHonouringDryRun report reads this set.
        Assert.Contains(DryRunHonouredLoadNodes.ApplyChanges, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.ApplyChanges2, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.DeployPipeline, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.SendEMail, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.GrafanaProvisionTenant, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.GrafanaDeprovisionTenant, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.SaveStreamDataInArchive, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.SaveTimeRangeStreamDataInArchive, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.SaveTimeRangeSeriesInArchive, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.SftpDelete, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.SftpUpload, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.ToDiscord, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.CommitNotificationState, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.ImportFromExcel, DryRunHonouredLoadNodes.All);
        Assert.Contains(DryRunHonouredLoadNodes.PostgreSqlWrite, DryRunHonouredLoadNodes.All);
        Assert.Equal(15, DryRunHonouredLoadNodes.All.Count);
    }

    [Fact]
    public async Task CommitNotificationStateNode_DryRun_RecordsIntentAndSkipsStateWrite()
    {
        const string dataPath = "$.notification";
        var recorder = new RecordingDebugger();
        var config = new CommitNotificationStateNodeConfiguration { Path = dataPath };
        var (dataContext, nodeContext, next) = BuildContext(config, recorder);

        var prepared = new PreparedNotification("670000000000000000009999", "000000000000000000000077", "user-1",
            "Subject", "Body", "Html", 2, DateTime.UtcNow,
            [new SentRow("000000000000000000000001", DateTime.UtcNow, DateTime.UtcNow), new SentRow("000000000000000000000002", DateTime.UtcNow, DateTime.UtcNow)],
            "000000000000000000000003", true, null);
        PreparedNotification? ignored;
        A.CallTo(() => dataContext.TryGet(dataPath, out ignored))
            .Returns(true)
            .AssignsOutAndRefParameters(prepared);

        var node = new CommitNotificationStateNode(next, EtlContext, new RecordingAdapterEventService(), A.Fake<ISubjectChannelLookup>());
        await node.ProcessObjectAsync(dataContext, nodeContext);

        AssertNoSessionOpened();
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        A.CallTo(() => dataContext.Set(dataPath, A<PreparedNotification?>._)).MustNotHaveHappened();

        var intent = Assert.Single(recorder.Intents,
            i => i.NodeTypeName == DryRunHonouredLoadNodes.CommitNotificationState);
        Assert.Equal("670000000000000000009999", intent.IntentData!["preferenceRtId"]!.GetValue<string>());
        Assert.Equal(2, intent.IntentData["newCount"]!.GetValue<int>());
        Assert.Equal(2, intent.IntentData["sentRowCount"]!.GetValue<int>());
    }

    /// <summary>
    /// Builds a root-level <see cref="INodeContext"/> bypassing
    /// <see cref="NodeContext.RegisterChildNode(string, uint, INodeConfiguration, IDataContext)"/>
    /// because that path casts the data context to the internal
    /// <c>IDebugSnapshotSource</c> contract — a cast the FakeItEasy proxy can't satisfy. The
    /// Load node under test receives a node context whose
    /// <see cref="INodeContext.PipelineExecutionMode"/> and
    /// <see cref="INodeContext.PipelineDebugger"/> are pre-set, which is the only surface
    /// the dry-run path actually depends on.
    /// </summary>
    private static (IDataContext DataContext, INodeContext NodeContext, NodeDelegate Next)
        BuildContext<TConfig>(TConfig config, IPipelineDebugger? debugger = null,
            IPipelineExecutionMode? executionMode = null)
        where TConfig : class, INodeConfiguration
    {
        executionMode ??= DryRunOn;
        var dataContext = A.Fake<IDataContext>();
        var sp = new ServiceCollection().BuildServiceProvider();
        var nodeContext = NodeContext.CreateRootNodeContext(
            sp,
            new NoOpLogger(),
            typeof(TConfig).Name.Replace("Configuration", ""),
            config,
            debugger,
            debugger == null ? null : executionMode);
        var next = A.Fake<NodeDelegate>();
        return (dataContext, nodeContext, next);
    }

    /// <summary>
    /// In-memory <see cref="IPipelineDebugger"/> stub. Captures RecordDryRunIntent calls
    /// for assertion; LogInput/LogOutput are deliberate no-ops so the production
    /// debug-capture path doesn't crash on a non-snapshot-source FakeItEasy proxy.
    /// </summary>
    private sealed class RecordingDebugger : IPipelineDebugger
    {
        public List<(string NodeTypeName, JsonNode? IntentData)> Intents { get; } = new();

        public IPipelineLogger Logger { get; } = new NoOpLogger();

        public void RegisterPipelineRtEntityId(RtEntityId pipelineRtEntityId, Guid pipelineExecutionId) { }
        public void BeginPipelineExecution() { }
        public Task EndPipelineExecutionAsync() => Task.CompletedTask;
        public void LogInput(string id, NodePath path, string? description, uint sequenceNumber, JsonNode? inputData) { }
        public void LogOutput(string id, NodePath path, string? description, uint sequenceNumber, JsonNode? outputData) { }

        public void RecordDryRunIntent(string id, NodePath path, string? description, uint sequenceNumber,
            string nodeTypeName, JsonNode? intentData)
        {
            Intents.Add((nodeTypeName, intentData));
        }

        public DebugInformationRoot GetDebugInformation() =>
            new() { DebugPoints = new List<DebugPointDto>() };
    }

    private sealed class NoOpLogger : IPipelineLogger
    {
        public void Debug(string nodeId, string nodePath, string message, params object[] args) { }
        public void Info(string nodeId, string nodePath, string message, params object[] args) { }
        public void Warning(string nodeId, string nodePath, string message, params object[] args) { }
        public void Error(string nodeId, string nodePath, string message, params object[] args) { }
        public void Error(string nodeId, string nodePath, Exception exception, string message, params object[] args) { }
    }
}
