using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.Logging;
using F = MeshAdapter.Sdk.IntegrationTests.Fixtures.RuntimeReadGuardPipelineFixture;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes;

/// <summary>
///     AB#9824, acceptance criterion 6: every pipeline node that may read runtime entities without a bound logs exactly
///     one warning (event 41001) per execution and node and counts <c>octo.engine.runtime_read.unbounded</c> once, with
///     the real orchestrator, the real nodes and MongoDB; a read with take within the limit logs and counts nothing;
///     the node's result is the same with the guard on (Warn) and off (Off), and Off logs and counts nothing.
///     AB#10354: GetRtEntitiesByType@1, GetQueryById@1 (simple queries) and GetAssociationTargets@1 read in pages of at
///     most MaxTake, so they log and count nothing and emit the paged-read event instead.
/// </summary>
/// <remarks>
///     Detection sits in the engine's runtime reads (engine-mongodb <c>RuntimeReadGuard</c>), so these tests prove the
///     wiring per node: the orchestrator's execution and node scope reach the read, and the node is named. Nodes whose
///     CK types are configurable are pointed at the test model; the read happens whatever the node does afterwards.
/// </remarks>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public class RuntimeReadGuardPipelineTests(F fixture) : IClassFixture<F>
{
    private const int UnboundedReadEvent = 41001;
    private const int WouldRefuseReadEvent = 41005;
    private const string WouldRefuseMode = "would_refuse";
    private const string MetricName = "octo.engine.runtime_read.unbounded";

    private static readonly OctoObjectId PipelineId = new("000000000000000000009824");

    // ------------------------------------------------------------------------------------------- per node

    [Fact]
    public async Task GetRtEntitiesByType_WithoutTake_ReadsInBoundedPages_LogsAndCountsNothing_SameResult() =>
        // AB#10354: without take the node reads in pages of at most MaxTake - no 41001, the same result.
        await AssertPagedSilentAsync("GetRtEntitiesByType@1", F.ControlType, $"""
            transformations:
              - type: GetRtEntitiesByType@1
                ckTypeId: {F.ControlType}
                targetPath: $.controls
            """, output => output.Should().Contain("control-1"));

    [Fact]
    public async Task GetRtEntitiesByType_NonUniqueSortKey_ReturnsEveryEntityExactlyOnceAcrossPages()
    {
        // AB#10354 AC4: seven entities share one sort key value; with pages of two every entity comes exactly once.
        await fixture.EnsureDuplicateSortKeyControlsAsync();
        const string yaml = $"""
            transformations:
              - type: GetRtEntitiesByType@1
                ckTypeId: {F.ControlType}
                sortOrders:
                  - attributeName: ControlName
                    sortOrder: Ascending
                targetPath: $.controls
            """;

        var paged = await AssertPagedSilentAsync("GetRtEntitiesByType@1", F.ControlType, yaml);

        var rtIds = JsonNode.Parse(paged)!["controls"]!["Items"]!.AsArray()
            .Select(i => i!["RtId"]!.GetValue<string>()).ToList();
        rtIds.Should().OnlyHaveUniqueItems();
        rtIds.Should().HaveCount(F.ControlCount + F.DuplicateSortKeyCount + fixture.RelatedControlCount +
                                 fixture.ArchivedTargetsLiveControlCount);
    }

    [Fact]
    public async Task GetRtEntitiesByType_WithTakeWithinTheLimit_LogsAndCountsNothing()
    {
        await AssertSilentAsync("GetRtEntitiesByType@1", $"""
            transformations:
              - type: GetRtEntitiesByType@1
                ckTypeId: {F.ControlType}
                take: 2
                targetPath: $.controls
            """);
    }

    [Fact]
    public async Task GetQueryById_SimpleQueryWithoutTake_ReadsInBoundedPages_LogsAndCountsNothing_SameResult()
    {
        // AB#10354: a simple query without take reads its entities in pages of at most MaxTake.
        var queryRtId = await fixture.CreateControlQueryAsync();
        await AssertPagedSilentAsync("GetQueryById@1", F.ControlType, $"""
            transformations:
              - type: GetQueryById@1
                queryRtId: '{queryRtId}'
                targetPath: $.result
            """, output => output.Should().Contain("control-1"));
    }

    [Fact]
    public async Task GetQueryById_AggregationQueryWithinItsBound_LogsAndCountsNothing()
    {
        // An aggregation has no take; its own entity and group bound applies.
        var queryRtId = await fixture.CreateControlAggregationQueryAsync();
        await AssertSilentAsync("GetQueryById@1", $"""
            transformations:
              - type: GetQueryById@1
                queryRtId: '{queryRtId}'
                targetPath: $.result
            """);
    }

    [Fact]
    public async Task GetQueryById_WithTakeWithinTheLimit_LogsAndCountsNothing()
    {
        var queryRtId = await fixture.CreateControlQueryAsync();
        await AssertSilentAsync("GetQueryById@1", $"""
            transformations:
              - type: GetQueryById@1
                queryRtId: '{queryRtId}'
                take: 10
                targetPath: $.result
            """);
    }

    [Fact]
    public async Task GetAssociationTargets_ThreeOrigins_ReadsBoundedPerOrigin_SameGroupedResult()
    {
        // AB#10354 AC5: origins with 0, 1 and 5 targets; with pages of two the grouped output is the same as with one
        // page, and the guard logs and counts nothing.
        var (emptyRole, manyRole) = await fixture.EnsurePagingRolesAsync();
        var input = new JsonObject
        {
            ["roles"] = new JsonArray(emptyRole, fixture.ProbeRoleRtId, manyRole)
        };
        var output = await AssertPagedSilentAsync("GetAssociationTargets@1", "System.Identity/User", """
            transformations:
              - type: GetAssociationTargets@1
                originRtIdPath: $.roles
                originCkTypeId: System.Identity/Role
                targetCkTypeId: System.Identity/User
                associationRoleId: System.Identity/AssignedRole
                graphDirection: Inbound
                targetPath: $.users
            """, input: input, pageSize: 2);

        var groups = JsonNode.Parse(output)!["users"]!.AsArray();
        var counts = groups.ToDictionary(g => g!["OriginRtId"]!.GetValue<string>(), g => g!["Items"]!.AsArray().Count);
        counts[fixture.ProbeRoleRtId].Should().Be(1);
        counts[manyRole].Should().Be(F.PagingRoleUserCount);
        groups.SelectMany(g => g!["Items"]!.AsArray()).Select(i => i!["RtId"]!.GetValue<string>()).Should()
            .OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task GetAssociationTargets_GraphDirectionAny_PagedOutputEqualsTheEnginesUnboundedAnyRead()
    {
        // AB#10354 AC5, Kassandra round 1: Any is read per direction in pages and merged like the engine. One origin
        // with 4 outbound and 3 inbound targets; one target is reachable on both ends (symmetric). With pages of two the
        // output equals one unbounded Any read of the engine: same targets, same order, the shared one once, the
        // totals summed.
        var origin = await fixture.EnsureRelatedControlsAsync();
        var output = await AssertPagedSilentAsync("GetAssociationTargets@1", F.ControlType, $"""
            transformations:
              - type: GetAssociationTargets@1
                originRtId: '{origin}'
                originCkTypeId: {F.ControlType}
                targetCkTypeId: {F.ControlType}
                associationRoleId: {F.RelatedRoleId}
                graphDirection: Any
                targetPath: $.related
            """, pageSize: 2);

        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        var type = new RtCkId<CkTypeId>(F.ControlType);
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var unbounded = await repository.GetRtAssociationTargetsAsync(session, [new OctoObjectId(origin)], type,
            new RtCkId<CkAssociationRoleId>(F.RelatedRoleId), type, GraphDirections.Any, null,
            RtEntityQueryOptions.Create(), null, null);
        await session.CommitTransactionAsync();
        var engine = unbounded.Single().Value;

        var group = JsonNode.Parse(output)!["related"]!.AsArray().Should().ContainSingle().Subject!;
        var items = group["Items"]!.AsArray().Select(i => i!["RtId"]!.GetValue<string>()).ToList();
        items.Should().Equal(engine.Items.Select(e => e.RtId.ToString()));
        items.Should().HaveCount(6, "4 outbound and 3 inbound targets, the shared one once");
        group["TotalCount"]!.GetValue<long>().Should().Be(engine.TotalCount);
    }

    [Fact]
    public async Task GetAssociationTargets_AnyWithSortAndFieldFilter_PagedOutputEqualsTheEnginesUnboundedRead()
    {
        // AB#10354 AC5, review app round 1: field filters and sort orders keep working across pages. Any with a sort
        // (ControlName descending) and a field filter, pages of two: the output equals one unbounded engine Any read
        // with the same options (the engine sorts each direction and concatenates inbound, then outbound).
        var origin = await fixture.EnsureRelatedControlsAsync();
        var output = await AssertPagedSilentAsync("GetAssociationTargets@1", F.ControlType, $"""
            transformations:
              - type: GetAssociationTargets@1
                originRtId: '{origin}'
                originCkTypeId: {F.ControlType}
                targetCkTypeId: {F.ControlType}
                associationRoleId: {F.RelatedRoleId}
                graphDirection: Any
                fieldFilters:
                  - attributePath: ControlName
                    operator: NotEquals
                    comparisonValue: related-out-0
                sortOrders:
                  - attributeName: ControlName
                    sortOrder: Descending
                targetPath: $.related
            """, pageSize: 2);

        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        var type = new RtCkId<CkTypeId>(F.ControlType);
        var options = RtEntityQueryOptions.Create().FieldNotEquals("ControlName", "related-out-0")
            .SortOrder("ControlName", SortOrders.Descending);
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var unbounded = await repository.GetRtAssociationTargetsAsync(session, [new OctoObjectId(origin)], type,
            new RtCkId<CkAssociationRoleId>(F.RelatedRoleId), type, GraphDirections.Any, null, options, null, null);
        await session.CommitTransactionAsync();
        var engine = unbounded.Single().Value;

        var group = JsonNode.Parse(output)!["related"]!.AsArray().Should().ContainSingle().Subject!;
        var items = group["Items"]!.AsArray().Select(i => i!["RtId"]!.GetValue<string>()).ToList();
        items.Should().Equal(engine.Items.Select(e => e.RtId.ToString()));
        items.Should().HaveCount(5, "6 targets without the filtered one");
        group["TotalCount"]!.GetValue<long>().Should().Be(engine.TotalCount);
    }

    [Fact]
    public async Task GetAssociationTargets_SortedWithArchivedTargets_TotalCountEqualsTheEnginesUnboundedRead()
    {
        // AB#10354 AC5, Kassandra (full round after the rebase): a sorted read without field filter and with a take
        // goes to the engine's optimized path, whose total counts the edges (also those to archived targets). The
        // paged output must keep the total of the former unbounded read: one origin, five outbound edges, two targets
        // archived, sort ControlName descending, pages of two.
        var origin = await fixture.EnsureOriginWithArchivedTargetsAsync();
        var output = await AssertPagedSilentAsync("GetAssociationTargets@1", F.ControlType, $"""
            transformations:
              - type: GetAssociationTargets@1
                originRtId: '{origin}'
                originCkTypeId: {F.ControlType}
                targetCkTypeId: {F.ControlType}
                associationRoleId: {F.RelatedRoleId}
                graphDirection: Outbound
                sortOrders:
                  - attributeName: ControlName
                    sortOrder: Descending
                targetPath: $.related
            """, pageSize: 2);

        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        var type = new RtCkId<CkTypeId>(F.ControlType);
        var options = RtEntityQueryOptions.Create().SortOrder("ControlName", SortOrders.Descending);
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var unbounded = await repository.GetRtAssociationTargetsAsync(session, [new OctoObjectId(origin)], type,
            new RtCkId<CkAssociationRoleId>(F.RelatedRoleId), type, GraphDirections.Outbound, null, options, null,
            null);
        await session.CommitTransactionAsync();
        var engine = unbounded.Single().Value;

        var group = JsonNode.Parse(output)!["related"]!.AsArray().Should().ContainSingle().Subject!;
        var items = group["Items"]!.AsArray().Select(i => i!["RtId"]!.GetValue<string>()).ToList();
        items.Should().Equal(engine.Items.Select(e => e.RtId.ToString()));
        items.Should().HaveCount(F.ArchivedTargetsLiveTargetCount, "the archived targets are not returned");
        group["TotalCount"]!.GetValue<long>().Should().Be(engine.TotalCount);
        engine.TotalCount.Should().Be(F.ArchivedTargetsLiveTargetCount, "the unbounded read counts the live targets");
    }

    [Fact]
    public async Task GetAssociationTargets_OneOrigin_LogsAndCountsNothing() =>
        // AB#10354: the node reads skip/take per origin in rounds of at most MaxTake.
        await AssertSilentAsync("GetAssociationTargets@1", $"""
            transformations:
              - type: GetAssociationTargets@1
                originRtId: '{fixture.ProbeRoleRtId}'
                originCkTypeId: System.Identity/Role
                targetCkTypeId: System.Identity/User
                associationRoleId: System.Identity/AssignedRole
                graphDirection: Inbound
                targetPath: $.users
            """);

    /// <summary>
    ///     AB#11254 (replaces <c>SimulateEnergyMeasurements_ReadsTheWholeType_WarnsOnce_AndCountsOnce</c>, which pinned
    ///     the former unbounded read and its 41001): both versions read their anchors and the anchors' parents in pages
    ///     of at most MaxTake and are never capped or refused. Off with the default limit is the reference. In Warn and
    ///     in Enforce, with MaxTake 1 (three anchors, three pages) and DefaultTake / MaxResultTake 1 (below the anchor
    ///     count), the node logs none of 41001, 41003, 41004 and 41005, counts nothing, simulates every anchor and
    ///     returns the reference output. Positive controls in the same settings show the guard is live: in Warn an
    ///     unbounded node (ImportDataPointMappings@1) logs 41001; in Enforce a node read with a take above MaxResultTake
    ///     (GetRtEntitiesByType@1 with take 5) is refused with 41004 (a read without take would fail only above
    ///     DefaultTake, 41003).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SimulateEnergyMeasurements_ReadsInBoundedPages_NeverCappedOrRefused_EveryAnchor(int version)
    {
        await fixture.EnsureSimulationAnchorsAsync();
        var nodeType = $"SimulateEnergyMeasurements@{version}";
        var summaryLine = version == 2 ? "    summaryOutputPath: $.summary" : string.Empty;
        var yaml = $"""
            transformations:
              - type: SimulateEnergyMeasurements@{version}
                startDate: '2026-01-01T00:00:00Z'
                numDays: 1
                energyMeasurementCkTypeId: {F.ReadingType}
                timeRangeCkRecordId: Basic/TimeRange
                amountCkRecordId: MeshAdapterIntegrationTest/Measurement
                parentAssociationRoleId: System/Related
                meteringPointCkTypeId: {F.SimulationParentType}
                producerCkTypeId: {F.SimulationParentType}
                entityUpdatesOutputPath: $.updates
            {summaryLine}
            """;
        int[] guardEvents = [UnboundedReadEvent, 41003, 41004, WouldRefuseReadEvent];
        try
        {
            fixture.GuardOptions.Mode = "Off";
            fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
            fixture.GuardOptions.DefaultTake = null;
            fixture.GuardOptions.MaxResultTake = null;
            var offStart = GuardLogCount();
            var reference = WithoutChangeTimes(await RunAsync(yaml, null));
            GuardEvents(offStart, guardEvents).Should().BeEmpty("mode Off logs nothing");
            AssertEveryAnchorSimulated(version, reference);

            foreach (var mode in new[] { "Warn", "Enforce" })
            {
                fixture.GuardOptions.Mode = mode;
                fixture.GuardOptions.MaxTake = 1;
                fixture.GuardOptions.DefaultTake = 1;
                fixture.GuardOptions.MaxResultTake = 1;
                var start = GuardLogCount();
                var count = CountFor(nodeType);
                var wouldRefuseCount = CountFor(nodeType, WouldRefuseMode);

                var output = WithoutChangeTimes(await RunAsync(yaml, null));

                GuardEvents(start, guardEvents).Select(e => $"{e.EventId.Id} {e.State.GetValueOrDefault("NodeType")}")
                    .Should().BeEmpty($"every read of {nodeType} is bounded and never capped or refused (mode {mode})");
                CountFor(nodeType).Should().Be(count, $"mode {mode} counts nothing");
                CountFor(nodeType, WouldRefuseMode).Should().Be(wouldRefuseCount);
                PagedReadEvents(start).Should().Contain(e => Equals(e.State["NodeType"], nodeType) &&
                                                             Equals(e.State["CkTypeId"], F.ReadingType),
                    "the anchors were read in more than one page");
                output.Should().Be(reference, $"paging does not change the result (mode {mode})");
                AssertEveryAnchorSimulated(version, output);

                // Positive control in the same settings: the guard is live.
                var controlStart = GuardLogCount();
                if (mode == "Warn")
                {
                    await RunAsync(ImportDataPointMappingsYaml, ImportDataPointMappingsInput());
                    GuardEvents(controlStart, [UnboundedReadEvent]).Should().Contain(
                        e => Equals(e.State["NodeType"], "ImportDataPointMappings@1"),
                        "an unbounded read in Warn logs 41001");
                }
                else
                {
                    try
                    {
                        await RunAsync($"""
                            transformations:
                              - type: GetRtEntitiesByType@1
                                ckTypeId: {F.ControlType}
                                take: 5
                                targetPath: $.controls
                            """, null);
                    }
                    catch (Exception)
                    {
                        // The refusal may end the execution; the event below is the evidence.
                    }

                    GuardEvents(controlStart, [41004]).Should().Contain(
                        e => Equals(e.State["NodeType"], "GetRtEntitiesByType@1"),
                        "a take above MaxResultTake is refused in Enforce");
                }
            }
        }
        finally
        {
            fixture.GuardOptions.Mode = "Warn";
            fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
            fixture.GuardOptions.DefaultTake = null;
            fixture.GuardOptions.MaxResultTake = null;
        }
    }

    // ------------------------------------------------------------------------------- AB#11347, AB#11348, AB#11308

    /// <summary>
    ///     AB#11347: without take the result is complete at the limit, and one entity above it the node fails with
    ///     <c>RUNTIME_READ_LIMIT_EXCEEDED</c> and event 41003. AB#11348: in Warn the same limits change nothing, and the
    ///     read that would fail is named with pipeline and hits.
    /// </summary>
    [Theory]
    [InlineData("GetRtEntitiesByType@1")]
    [InlineData("GetQueryById@1")]
    [InlineData("GetAssociationTargets@1")]
    public async Task WithoutTake_CompleteAtTheLimit_FailsAboveIt_AndWarnOnlyReports(string nodeType)
    {
        var yaml = await PipelineWithoutTakeAsync(nodeType);
        int[] caseEvents = [41003, 41004, WouldRefuseReadEvent, 41007, 41008];
        try
        {
            SetGuard("Off", null, null);
            var reference = await RunAsync(yaml, null);
            var hits = CountItems(nodeType, reference);
            hits.Should().BeGreaterThan(3, "the read needs more than one page of two");

            // Exactly at the limit: complete, in both modes.
            foreach (var mode in new[] { "Warn", "Enforce" })
            {
                SetGuard(mode, hits, hits + 10);
                var atLimit = GuardLogCount();
                var paged = CaseCount(nodeType, "paged");
                (await RunAsync(yaml, null)).Should().Be(reference);
                GuardEvents(atLimit, caseEvents).Should().BeEmpty($"the read is complete (mode {mode})");
                CaseCount(nodeType, "paged").Should().Be(paged + 1);
            }

            // One above, Warn: the result is unchanged, the read is named once.
            SetGuard("Warn", hits - 1, hits + 10);
            var warnStart = GuardLogCount();
            var wouldFail = CaseCount(nodeType, "would_fail");
            (await RunAsync(yaml, null)).Should().Be(reference);
            var warning = GuardEvents(warnStart, caseEvents).Should().ContainSingle().Subject;
            warning.EventId.Id.Should().Be(41007);
            warning.State["NodeType"].Should().Be(nodeType);
            warning.State["PipelineId"].Should().Be(PipelineId.ToString());
            warning.State["Hits"].Should().Be((long)hits);
            warning.State["EnforceLimit"].Should().Be(hits - 1);
            CaseCount(nodeType, "would_fail").Should().Be(wouldFail + 1);

            // One above, Enforce: the node fails with the coded error.
            SetGuard("Enforce", hits - 1, hits + 10);
            var enforceStart = GuardLogCount();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(yaml, null));
            error.ToString().Should().Contain("RUNTIME_READ_LIMIT_EXCEEDED").And.Contain(nodeType);
            GuardEvents(enforceStart, caseEvents).Should().ContainSingle().Which.EventId.Id.Should().Be(41003);
        }
        finally
        {
            ResetGuard();
        }
    }

    /// <summary>AB#11308: an aggregation above its entity bound fails in Enforce and is only reported in Warn.</summary>
    [Fact]
    public async Task GetQueryById_Aggregation_AboveTheBound_FailsInEnforce_AndIsUnchangedInWarn()
    {
        var yaml = $"""
            transformations:
              - type: GetQueryById@1
                queryRtId: '{await fixture.CreateControlAggregationQueryAsync()}'
                targetPath: $.result
            """;
        try
        {
            SetGuard("Off", null, null);
            var reference = await RunAsync(yaml, null);

            foreach (var mode in new[] { "Warn", "Enforce" })
            {
                SetGuard(mode, null, null);
                var within = GuardLogCount();
                var unbounded = CountFor("GetQueryById@1");
                (await RunAsync(yaml, null)).Should().Be(reference, "the default bound is 10000 entities");
                GuardEvents(within, [UnboundedReadEvent, 41006]).Should()
                    .BeEmpty($"an aggregation within its bound is no unbounded read (mode {mode})");
                CountFor("GetQueryById@1").Should().Be(unbounded);
            }

            SetGuard("Warn", null, 1);
            var start = GuardLogCount();
            (await RunAsync(yaml, null)).Should().Be(reference);
            var warning = GuardEvents(start, [41006]).Should().ContainSingle().Subject;
            warning.State["NodeType"].Should().Be("GetQueryById@1");
            warning.State["PipelineId"].Should().Be(PipelineId.ToString());

            SetGuard("Enforce", null, 1);
            var enforceStart = GuardLogCount();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(yaml, null));
            error.ToString().Should().Contain("RUNTIME_READ_LIMIT_EXCEEDED").And.Contain("more than 1 entities");
            GuardEvents(enforceStart, [41006]).Should().ContainSingle()
                .Which.State["NodeType"].Should().Be("GetQueryById@1");
        }
        finally
        {
            ResetGuard();
        }
    }

    /// <summary>
    ///     AB#11308: a grouping aggregation is complete at its group bound; one above it fails in Enforce and is only
    ///     reported in Warn.
    /// </summary>
    [Fact]
    public async Task GetQueryById_Grouping_CompleteAtTheGroupBound_FailsAboveItInEnforce_AndIsUnchangedInWarn()
    {
        var yaml = $"""
            transformations:
              - type: GetQueryById@1
                queryRtId: '{await fixture.CreateControlGroupingQueryAsync()}'
                targetPath: $.result
            """;

        // The query has no sort order, so the order of the groups is not part of the result.
        async Task<List<string>> GroupsAsync() =>
            JsonNode.Parse(await RunAsync(yaml, null))!["result"]!["Rows"]!.AsArray()
                .Select(row => row!.ToJsonString()).Order(StringComparer.Ordinal).ToList();

        try
        {
            SetGuard("Off", null, null);
            var reference = await GroupsAsync();
            reference.Count.Should().BeGreaterThan(1, "one below the number of groups must still be a valid bound");

            foreach (var mode in new[] { "Warn", "Enforce" })
            {
                SetGuard(mode, null, null);
                fixture.GuardOptions.MaxGroups = reference.Count;
                var atLimit = GuardLogCount();
                var unbounded = CountFor("GetQueryById@1");
                (await GroupsAsync()).Should().Equal(reference);
                GuardEvents(atLimit, [UnboundedReadEvent, 41006]).Should()
                    .BeEmpty($"the result is complete (mode {mode})");
                CountFor("GetQueryById@1").Should().Be(unbounded);
            }

            SetGuard("Warn", null, null);
            fixture.GuardOptions.MaxGroups = reference.Count - 1;
            var start = GuardLogCount();
            (await GroupsAsync()).Should().Equal(reference);
            var warning = GuardEvents(start, [41006]).Should().ContainSingle().Subject;
            warning.State["NodeType"].Should().Be("GetQueryById@1");
            warning.State["PipelineId"].Should().Be(PipelineId.ToString());

            SetGuard("Enforce", null, null);
            var enforceStart = GuardLogCount();
            var error = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(yaml, null));
            error.ToString().Should().Contain("RUNTIME_READ_LIMIT_EXCEEDED")
                .And.Contain($"more than {reference.Count - 1} groups");
            GuardEvents(enforceStart, [41006]).Should().ContainSingle()
                .Which.State["NodeType"].Should().Be("GetQueryById@1");
        }
        finally
        {
            ResetGuard();
        }
    }

    private void SetGuard(string mode, int? defaultTake, int? maxResultTake)
    {
        fixture.GuardOptions.Mode = mode;
        fixture.GuardOptions.MaxTake = 2;
        fixture.GuardOptions.DefaultTake = defaultTake;
        fixture.GuardOptions.MaxResultTake = maxResultTake;
    }

    private void ResetGuard()
    {
        SetGuard("Warn", null, null);
        fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
        fixture.GuardOptions.MaxGroups = RuntimeReadGuardOptions.DefaultMaxGroups;
    }

    private async Task<string> PipelineWithoutTakeAsync(string nodeType) => nodeType switch
    {
        "GetRtEntitiesByType@1" => $"""
            transformations:
              - type: GetRtEntitiesByType@1
                ckTypeId: {F.ControlType}
                targetPath: $.result
            """,
        "GetQueryById@1" => $"""
            transformations:
              - type: GetQueryById@1
                queryRtId: '{await fixture.CreateControlQueryAsync()}'
                targetPath: $.result
            """,
        _ => $"""
            transformations:
              - type: GetAssociationTargets@1
                originRtId: '{await fixture.EnsureRelatedControlsAsync()}'
                originCkTypeId: {F.ControlType}
                targetCkTypeId: {F.ControlType}
                associationRoleId: {F.RelatedRoleId}
                graphDirection: Any
                targetPath: $.result
            """
    };

    private static int CountItems(string nodeType, string output)
    {
        var result = JsonNode.Parse(output)!["result"]!;
        return nodeType switch
        {
            "GetRtEntitiesByType@1" => result["Items"]!.AsArray().Count,
            "GetQueryById@1" => result["Rows"]!.AsArray().Count,
            _ => result.AsArray().Single()!["Items"]!.AsArray().Count
        };
    }

    private const string ImportDataPointMappingsYaml = """
        transformations:
          - type: ImportDataPointMappings@1
            path: $.doc
            targetPath: $.imported
        """;

    private static JsonObject ImportDataPointMappingsInput() => new()
    {
        ["doc"] = new JsonObject
        {
            ["version"] = 1,
            ["mappingCkTypeId"] = "System.Communication/DataPointMapping",
            ["mappings"] = new JsonArray(new JsonObject
            {
                ["name"] = "m1",
                ["enabled"] = true,
                ["sourceAttributePath"] = "ControlName",
                ["targetAttributePath"] = "ContactName",
                ["mappingExpression"] = "",
                ["source"] = new JsonObject
                    { ["ckTypeId"] = F.ControlType, ["rtId"] = OctoObjectId.GenerateNewId().ToString() },
                ["target"] = new JsonObject
                    { ["ckTypeId"] = F.ContactType, ["rtId"] = OctoObjectId.GenerateNewId().ToString() }
            })
        }
    };

    /// <summary>Every seeded anchor is in the output: @1 96 datapoints each, @2 every anchor found with its parent.</summary>
    private static void AssertEveryAnchorSimulated(int version, string output)
    {
        var root = JsonNode.Parse(output)!;
        if (version == 1)
        {
            root["updates"]!.AsArray().Should().HaveCount(F.SimulationAnchorCount * 96,
                "every anchor gets the 96 slots of one day");
            return;
        }

        // The test anchors carry no ObisCode, so @2 skips each one as not a raw channel - which it can only say after
        // it found the anchor's parent (an anchor without parent is skipped as NoParentMeteringPoint).
        var summary = root["summary"]!;
        summary["AnchorsTotal"]!.GetValue<int>().Should().Be(F.SimulationAnchorCount);
        var skipped = summary["AnchorsSkipped"]!.AsObject();
        skipped.Select(p => p.Key).Should().Equal("NotARawChannel");
        skipped["NotARawChannel"]!.GetValue<int>().Should().Be(F.SimulationAnchorCount);
    }

    /// <summary>The output without the change time of each datapoint (the node stamps DateTime.UtcNow).</summary>
    private static string WithoutChangeTimes(string output) =>
        System.Text.RegularExpressions.Regex.Replace(output, "\"RtChangedDateTime\":\"[^\"]*\"",
            "\"RtChangedDateTime\":\"-\"");

    private List<F.GuardLogEntry> GuardEvents(int start, int[] ids)
    {
        lock (fixture.GuardLog)
        {
            return fixture.GuardLog.Skip(start).Where(e => ids.Contains(e.EventId.Id)).ToList();
        }
    }

    // BuildMappingTargets@1 reads the fixed type System.Communication/DataPointMapping, whose model lives in the
    // communication controller and is not available here; since AB#11213 it reads that type in bounded pages like the
    // other mapping nodes and is verified on the lane stack (a tenant with System.Communication).

    [Fact]
    public async Task ExportDataPointMappings_ReadsInBoundedPages_WarnAndEnforceLogNothing_SameResult() =>
        // AB#11213: the export reads every mapping in pages of at most MaxTake - no 41001, the same result.
        await AssertBoundedAsync("ExportDataPointMappings@1", $"""
            transformations:
              - type: ExportDataPointMappings@1
                mappingCkTypeId: {F.ContactType}
                targetPath: $.export
            """);

    [Fact]
    public async Task ImportDataPointMappings_TwoTypeReadsInOneNode_WarnOnce_AndCountOnce()
    {
        var input = new JsonObject
        {
            ["doc"] = new JsonObject
            {
                ["version"] = 1,
                ["mappingCkTypeId"] = "System.Communication/DataPointMapping",
                ["mappings"] = new JsonArray(new JsonObject
                {
                    ["name"] = "m1",
                    ["enabled"] = true,
                    ["sourceAttributePath"] = "ControlName",
                    ["targetAttributePath"] = "ContactName",
                    ["mappingExpression"] = "",
                    ["source"] = new JsonObject { ["ckTypeId"] = F.ControlType, ["rtId"] = OctoObjectId.GenerateNewId().ToString() },
                    ["target"] = new JsonObject { ["ckTypeId"] = F.ContactType, ["rtId"] = OctoObjectId.GenerateNewId().ToString() }
                })
            }
        };

        // Two unbounded reads (source and target type) in one node: one warning for the node, as the criterion says;
        // the counter counts the node's first unbounded read (one series, one increment).
        await AssertReportedOnceAsync("ImportDataPointMappings@1", """
            transformations:
              - type: ImportDataPointMappings@1
                path: $.doc
                targetPath: $.imported
            """, input: input);
    }

    [Fact]
    public async Task GenerateDataPointMappings_ReadsInBoundedPages_WarnAndEnforceLogNothing_SameResult() =>
        // AB#11213: containers, controls and targets are read in pages of at most MaxTake.
        await AssertBoundedAsync("GenerateDataPointMappings@1", $"""
            transformations:
              - type: GenerateDataPointMappings@1
                sourceContainerCkTypeId: {F.ReadingType}
                sourceControlCkTypeId: {F.ControlType}
                targetCkTypeId: {F.ContactType}
                targetPath: $.suggestions
            """);

    [Fact]
    public async Task RegisterSelfReportedMeteringPoint_LookupByNumber_ReadsInBoundedPages_WarnAndEnforceLogNothing() =>
        // The producer type is pointed at TestControl, whose seeded entity carries the number: the consumer request
        // reads the producers by number and is refused with a direction conflict - the same result in every mode.
        // AB#11213: the lookup reads in pages of at most MaxTake (before: take int.MaxValue, 41001).
        await AssertBoundedAsync("RegisterSelfReportedMeteringPoint@1", $"""
            transformations:
              - type: RegisterSelfReportedMeteringPoint@1
                requestPath: $.body
                targetPath: $.result
                producerCkTypeId: {F.ControlType}
                consumerCkTypeId: {F.ContactType}
                meteringPointNumberAttribute: ControlName
            """, output => output.Should().Contain("other direction"),
            new JsonObject
            {
                ["body"] = new JsonObject
                {
                    ["meteringPointNumber"] = F.MeteringPointNumber,
                    ["direction"] = "consumption"
                }
            });

    // ------------------------------------------------------------------------------- outside a pipeline

    /// <summary>
    ///     The engine hook without pipeline context: a read of the host itself is reported with caller <c>unknown</c>,
    ///     at most once per tenant and CK type and hour - and the lease invariant: when the pooled adapter releases
    ///     the tenant (<c>CkModelCacheLeaseParticipant.LeaveLeaseAsync</c> calls
    ///     <c>InvalidateTenantResolveImportGuards</c>), that throttle of the tenant is dropped, so nothing of it
    ///     outlives the lease.
    /// </summary>
    [Fact]
    public async Task ReadWithoutPipelineContext_IsReportedAsUnknownOnce_AndTheLeaseReleaseForgetsTheThrottle()
    {
        fixture.GuardOptions.Mode = "Warn";
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(fixture.GetService<ICkCacheService>());
        var type = new RtCkId<CkTypeId>(F.ContactType);
        var start = GuardWarningCount();

        async Task ReadAsync()
        {
            using var session = await repository.GetSessionAsync();
            await repository.GetRtEntitiesByTypeAsync(session, type, RtEntityQueryOptions.Create());
        }

        await ReadAsync();
        await ReadAsync();
        var afterTwo = GuardWarnings(start);
        afterTwo.Should().ContainSingle();
        afterTwo[0].State["NodeType"].Should().Be("unknown");
        afterTwo[0].State["TenantId"].Should().Be(repository.TenantId);

        fixture.GetSystemContext().InvalidateTenantResolveImportGuards(repository.TenantId);
        await ReadAsync();

        GuardWarnings(start).Should().HaveCount(2, "the release forgot the tenant's throttle");
    }

    // -------------------------------------------------------------------------------------------- helpers

    private async Task AssertReportedOnceAsync(string nodeType, string yaml, Action<string>? checkOutput = null,
        JsonObject? input = null)
    {
        // Off: nothing logged, nothing counted.
        fixture.GuardOptions.Mode = "Off";
        var offStart = GuardWarningCount();
        var offCount = CountFor(nodeType);
        var offOutput = await RunAsync(yaml, input);
        GuardWarnings(offStart).Should().BeEmpty("mode Off logs nothing");
        CountFor(nodeType).Should().Be(offCount, "mode Off counts nothing");

        // Warn, two executions: one warning and one count per execution and node.
        fixture.GuardOptions.Mode = "Warn";
        var warnStart = GuardWarningCount();
        var warnCount = CountFor(nodeType);
        var warnOutput = await RunAsync(yaml, input);
        var secondOutput = await RunAsync(yaml, input);

        var warnings = GuardWarnings(warnStart);
        warnings.Should().HaveCount(2, "one warning per execution and node");
        warnings.Should().AllSatisfy(w =>
        {
            w.Level.Should().Be(LogLevel.Warning);
            w.State["NodeType"].Should().Be(nodeType);
            w.State["PipelineId"].Should().Be(PipelineId.ToString());
            w.State["TenantId"].Should().Be(fixture.GetSystemContext().GetSystemTenantRepository().TenantId);
        });
        warnings.Select(w => w.State["ExecutionId"]).Distinct().Should().HaveCount(2);
        (CountFor(nodeType) - warnCount).Should().Be(2, "one count per execution and node");

        // No behaviour change: the same result with the guard on and off.
        warnOutput.Should().Be(offOutput);
        secondOutput.Should().Be(offOutput);
        checkOutput?.Invoke(warnOutput);
    }

    /// <summary>
    ///     AB#10354: the node reads in bounded pages. With the default limit and with a limit of
    ///     <paramref name="pageSize" /> (so that the seeded data needs more than one page) the guard logs and counts
    ///     nothing, the result is the same, and the small limit emits the paged-read event (41101) with node type, CK
    ///     type and total. Returns the output of the paged run.
    ///     Without planned limits (no <c>DefaultTake</c>, no <c>MaxResultTake</c>) a read is never reported as one
    ///     <c>Enforce</c> would refuse (AB#11348).
    /// </summary>
    private async Task<string> AssertPagedSilentAsync(string nodeType, string ckTypeId, string yaml,
        Action<string>? checkOutput = null, int pageSize = 1, JsonObject? input = null)
    {
        fixture.GuardOptions.Mode = "Warn";
        var start = GuardWarningCount();
        var count = CountFor(nodeType);
        var wouldRefuseCount = CountFor(nodeType, WouldRefuseMode);
        try
        {
            fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
            var singleStart = GuardLogCount();
            var singlePage = await RunAsync(yaml, input);
            // Kassandra round 2: one read (per direction of Any) is no paged read and emits no 41101.
            PagedReadEvents(singleStart).Should().BeEmpty("the data fits into one page of the default limit");

            fixture.GuardOptions.MaxTake = pageSize;
            var pagedStart = GuardLogCount();
            var paged = await RunAsync(yaml, input);

            GuardWarnings(start).Should().BeEmpty("every read of the node is bounded (AB#10354)");
            CountFor(nodeType).Should().Be(count);
            var dryRun = WouldRefuseWarnings(start);
            dryRun.Should().BeEmpty("without planned limits a read is not judged (AB#11348)");
            CountFor(nodeType, WouldRefuseMode).Should().Be(wouldRefuseCount);
            paged.Should().Be(singlePage, "paging does not change the result");
            var signal = PagedReadEvents(pagedStart).Should().ContainSingle().Subject;
            signal.Level.Should().Be(LogLevel.Information);
            signal.State["NodeType"].Should().Be(nodeType);
            signal.State["CkTypeId"].Should().Be(ckTypeId);
            ((long)signal.State["TotalCount"]!).Should().BeGreaterThan(pageSize);
            checkOutput?.Invoke(paged);
            return paged;
        }
        finally
        {
            fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
        }
    }

    /// <summary>
    ///     AB#11213: a node that reads whole CK types through <c>RtReadPaging</c> without cap. Its result in mode
    ///     <c>Off</c> with the default limit is the reference; in <c>Warn</c> and in <c>Enforce</c> (no
    ///     <c>DefaultTake</c>) with a limit of one entity per read, so that every read with more than one match needs
    ///     several pages, the guard logs none of the events 41001 (unbounded), 41003 (capped), 41004 (refused) and 41005
    ///     (would refuse), counts nothing, and the result is the same.
    /// </summary>
    private async Task AssertBoundedAsync(string nodeType, string yaml, Action<string>? checkOutput = null,
        JsonObject? input = null)
    {
        int[] guardEvents = [UnboundedReadEvent, 41003, 41004, WouldRefuseReadEvent];
        try
        {
            fixture.GuardOptions.Mode = "Off";
            fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
            var reference = await RunAsync(yaml, input);

            foreach (var mode in new[] { "Warn", "Enforce" })
            {
                fixture.GuardOptions.Mode = mode;
                fixture.GuardOptions.MaxTake = 1;
                var start = GuardLogCount();
                var count = CountFor(nodeType);
                var wouldRefuseCount = CountFor(nodeType, WouldRefuseMode);

                var output = await RunAsync(yaml, input);

                List<F.GuardLogEntry> events;
                lock (fixture.GuardLog)
                {
                    events = fixture.GuardLog.Skip(start).Where(e => guardEvents.Contains(e.EventId.Id)).ToList();
                }

                events.Select(e => $"{e.EventId.Id} {e.State.GetValueOrDefault("NodeType")}").Should()
                    .BeEmpty($"every read of {nodeType} is bounded and never capped or refused (mode {mode})");
                CountFor(nodeType).Should().Be(count, $"mode {mode} counts nothing");
                CountFor(nodeType, WouldRefuseMode).Should().Be(wouldRefuseCount);
                output.Should().Be(reference, $"paging does not change the result (mode {mode})");
            }

            checkOutput?.Invoke(reference);
        }
        finally
        {
            fixture.GuardOptions.Mode = "Warn";
            fixture.GuardOptions.MaxTake = RuntimeReadGuardOptions.DefaultMaxTake;
        }
    }

    private int GuardLogCount()
    {
        lock (fixture.GuardLog)
        {
            return fixture.GuardLog.Count;
        }
    }

    private List<F.GuardLogEntry> PagedReadEvents(int start)
    {
        lock (fixture.GuardLog)
        {
            return fixture.GuardLog.Skip(start).Where(e => e.EventId.Id == RtReadPaging.PagedReadEvent.Id).ToList();
        }
    }

    private async Task AssertSilentAsync(string nodeType, string yaml)
    {
        fixture.GuardOptions.Mode = "Warn";
        var start = GuardWarningCount();
        var count = CountFor(nodeType);

        await RunAsync(yaml, null);

        GuardWarnings(start).Should().BeEmpty("the read is within its take or its aggregation bound");
        CountFor(nodeType).Should().Be(count);
    }

    private int GuardWarningCount()
    {
        lock (fixture.GuardLog)
        {
            return fixture.GuardLog.Count;
        }
    }

    private List<F.GuardLogEntry> WouldRefuseWarnings(int start)
    {
        lock (fixture.GuardLog)
        {
            return fixture.GuardLog.Skip(start).Where(e => e.EventId.Id == WouldRefuseReadEvent).ToList();
        }
    }

    private List<F.GuardLogEntry> GuardWarnings(int start)
    {
        lock (fixture.GuardLog)
        {
            return fixture.GuardLog.Skip(start).Where(e => e.EventId.Id == UnboundedReadEvent).ToList();
        }
    }

    /// <summary>
    ///     The counter value for the node type in this host's meter (all CK types summed). Without
    ///     <paramref name="mode" /> all modes except the dry run <c>would_refuse</c> are summed, with it only
    ///     that mode. The first collection of a new series is 0 by design, so the second one is read.
    /// </summary>
    private long CountFor(string nodeType, string? mode = null) => Collect(MetricName, nodeType, "mode",
        measured => mode is null ? measured != WouldRefuseMode : measured == mode);

    /// <summary>The count of one case of <c>octo.engine.runtime_read.node_reads</c> for the node type (AB#11348).</summary>
    private long CaseCount(string nodeType, string readCase) =>
        Collect("octo.engine.runtime_read.node_reads", nodeType, "case", measured => measured == readCase);

    private long Collect(string metric, string nodeType, string label, Func<string?, bool> matches)
    {
        var meterFactory = fixture.MeterFactory;
        long total = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == metric && ReferenceEquals(instrument.Meter.Scope, meterFactory))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var nodeMatches = false;
            string? measured = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "node_type" && Equals(tag.Value, nodeType))
                {
                    nodeMatches = true;
                }
                else if (tag.Key == label)
                {
                    measured = tag.Value as string;
                }
            }

            if (nodeMatches && matches(measured))
            {
                total += value;
            }
        });
        listener.Start();
        listener.RecordObservableInstruments();
        total = 0;
        listener.RecordObservableInstruments();
        return total;
    }

    private async Task<string> RunAsync(string yaml, JsonObject? input)
    {
        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(fixture.GetService<ICkCacheService>());
        var globalConfig = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => globalConfig.GetNames()).Returns(Enumerable.Empty<string>());
        A.CallTo(() => globalConfig.IsDefined(A<string>._)).Returns(false);
        IMeshEtlContext etlContext = new MeshEtlContext(repository.TenantId, repository, PipelineId, Guid.NewGuid(),
            new RtEntityId("System/RtDataPipeline", PipelineId), DateTime.UtcNow, null, globalConfig,
            new Dictionary<string, object?>());

        var definition = await fixture.GetService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);
        var result = await fixture.GetService<IEtlDataOrchestrator>()
            .ExecutePipelineAsync(definition, etlContext, value: (JsonObject?)input?.DeepClone() ?? new JsonObject());
        var node = result as JsonNode ?? JsonSerializer.SerializeToNode(result);
        return node?.ToJsonString() ?? string.Empty;
    }
}
