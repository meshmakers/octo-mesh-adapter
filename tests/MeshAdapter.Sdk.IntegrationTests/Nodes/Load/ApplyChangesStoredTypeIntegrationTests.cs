using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Load;

/// <summary>
///     AB#10499 (closure condition of AB#10489): <c>ApplyChanges@2</c> on a pipeline caller's session never
///     writes an entity stored as another type. <c>MeshAdapterIntegrationTest/GuardedSetting</c> (writeAccess: one
///     in-process channel only) and the unguarded <c>OpenSetting</c> share the collection of their root; a caller
///     without any role names <c>OpenSetting</c> with the rtId of a stored <c>GuardedSetting</c>. The tenant has no
///     data-policy rule. Real orchestrator, real nodes (<c>CreateUpdateInfo@1</c>, <c>ApplyChanges@2</c>), MongoDB.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public class ApplyChangesStoredTypeIntegrationTests(PipelineExecutionFixture fixture)
    : IClassFixture<PipelineExecutionFixture>
{
    private const string GuardedType = "MeshAdapterIntegrationTest/GuardedSetting";
    private const string OpenType = "MeshAdapterIntegrationTest/OpenSetting";
    private static readonly OctoObjectId PipelineId = new("000000000000000000010499");

    private static readonly VerifiedPrincipal RoleLessCaller = new("u-10499-noroles", null, null, null, []);

    private static string Pipeline(string updateKind, string ckTypeId) => $"""
        transformations:
          - type: CreateUpdateInfo@1
            targetPath: $._changes
            targetValueKind: Array
            updateKind: {updateKind}
            ckTypeId: {ckTypeId}
            rtIdPath: $.rtId
            attributeUpdates:
              - attributeName: SettingValue
                attributeValueType: String
                valuePath: $.value
          - type: ApplyChanges@2
            entityUpdatesPath: $._changes
        """;

    [Fact]
    public async Task UpdateNamedAsTheSibling_WithTheRtIdOfAGuardedEntity_IsAnsweredLikeAMissingEntity_AndWritesNothing()
    {
        fixture.EnsureInitialized();
        await AssertTheTenantHasNoDataPolicyRuleAsync();
        var guardedRtId = await StoreAsync(GuardedType, "keep");

        var siblingAnswer = await FailureOfAsync(Pipeline("UPDATE", OpenType), guardedRtId);
        var missingRtId = OctoObjectId.GenerateNewId();
        var missingAnswer = await FailureOfAsync(Pipeline("UPDATE", OpenType), missingRtId);

        Masked(siblingAnswer, guardedRtId).Should().Be(Masked(missingAnswer, missingRtId));
        (await ReadRawAsync(guardedRtId)).Should().Be((GuardedType, "keep"));
    }

    [Fact]
    public async Task UpdateNamedAsTheStoredType_IsRefusedByWriteAccess_AndWritesNothing()
    {
        // The control of the bypass: naming the stored type, the caller meets the type's writeAccess (message 144).
        fixture.EnsureInitialized();
        var guardedRtId = await StoreAsync(GuardedType, "keep");

        var answer = await FailureOfAsync(Pipeline("UPDATE", GuardedType), guardedRtId);

        answer.Should().Contain("Error 144").And.Contain("restricted by the 'writeAccess'").And.Contain("GuardedSetting");
        (await ReadRawAsync(guardedRtId)).Should().Be((GuardedType, "keep"));
    }

    [Fact]
    public async Task UpdateOfAnUnguardedEntityStoredAsItsOwnType_StillWrites()
    {
        fixture.EnsureInitialized();
        var openRtId = await StoreAsync(OpenType, "before");

        await RunAsync(Pipeline("UPDATE", OpenType), openRtId, "after");

        (await ReadRawAsync(openRtId)).Should().Be((OpenType, "after"));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    /// <summary>The case of the closure condition: a tenant without any data-policy rule.</summary>
    private async Task AssertTheTenantHasNoDataPolicyRuleAsync()
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        var table = await fixture.GetService<IDataPermissionResolver>().GetPolicyTableAsync(repository);
        table.HasRules.Should().BeFalse("the stored-type invariant must hold without any data-policy rule");
    }

    private async Task<OctoObjectId> StoreAsync(string ckTypeId, string value)
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(fixture.GetService<ICkCacheService>());
        var rtId = OctoObjectId.GenerateNewId();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        await repository.ApplyChangesAsync(session,
            [EntityUpdateInfo<RtEntity>.CreateInsert(new RtEntity(new RtCkId<CkTypeId>(ckTypeId), rtId,
                new Dictionary<string, object?> { ["SettingValue"] = value }))], new OperationResult());
        await session.CommitTransactionAsync();
        return rtId;
    }

    private async Task<(string CkTypeId, string? Value)> ReadRawAsync(OctoObjectId rtId)
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        using var session = await repository.GetSessionAsync();
        var raw = (await repository.GetRawRtEntitiesByRtIdAsync(session, new RtCkId<CkTypeId>(OpenType), [rtId]))
            .Single();
        // The stored type carries its element version (ckLanguage 2: GuardedSetting-1); compared without it.
        return (System.Text.RegularExpressions.Regex.Replace(raw.CkTypeId!.FullName, "-\\d+$", string.Empty),
            raw.GetAttributeValueOrDefault("SettingValue")?.ToString());
    }

    /// <summary>
    ///     The answer with the rtId and the ids of the run masked: execution GUIDs, ISO timestamps and the short time
    ///     ("14:07", "2:07 PM") an operation message starts with.
    /// </summary>
    private static string Masked(string answer, OctoObjectId rtId)
    {
        var masked = answer.Replace(rtId.ToString(), "<rtId>");
        masked = System.Text.RegularExpressions.Regex.Replace(masked,
            "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", "<guid>");
        masked = System.Text.RegularExpressions.Regex.Replace(masked,
            @"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?Z?", "<time>");
        return System.Text.RegularExpressions.Regex.Replace(masked, @"\b\d{1,2}:\d{2}( [AP]M)?\b", "<time>");
    }

    /// <summary>The failure of a run, as its exception chain (types and messages).</summary>
    private async Task<string> FailureOfAsync(string yaml, OctoObjectId rtId)
    {
        var act = () => RunAsync(yaml, rtId, "rewritten");
        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        var parts = new List<string>();
        for (var current = thrown; current != null; current = current.InnerException)
        {
            parts.Add($"{current.GetType().Name}: {current.Message}");
        }

        return string.Join(" <- ", parts);
    }

    private async Task RunAsync(string yaml, OctoObjectId rtId, string value)
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(fixture.GetService<ICkCacheService>());

        var globalConfig = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => globalConfig.GetNames()).Returns(Enumerable.Empty<string>());
        A.CallTo(() => globalConfig.IsDefined(A<string>._)).Returns(false);
        IMeshEtlContext etlContext = new MeshEtlContext(repository.TenantId, repository, PipelineId, Guid.NewGuid(),
            new RtEntityId("System/RtDataPipeline", PipelineId), DateTime.UtcNow, null, globalConfig,
            new Dictionary<string, object?>(), verifiedPrincipal: RoleLessCaller);

        var serializer = fixture.GetService<IPipelineConfigurationSerializer>();
        var definition = await serializer.DeserializeAsync(yaml);
        var orchestrator = fixture.GetService<IEtlDataOrchestrator>();

        var result = await orchestrator.ExecutePipelineAsync(definition, etlContext,
            value: new JsonObject { ["rtId"] = rtId.ToString(), ["value"] = value });
        _ = result as JsonNode ?? JsonSerializer.SerializeToNode(result);
    }
}
