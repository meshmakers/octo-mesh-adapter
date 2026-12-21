using System.Diagnostics.Metrics;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeshAdapter.Sdk.IntegrationTests.Fixtures;

/// <summary>
///     AB#9824: real pipelines (real orchestrator, real mesh adapter nodes, MongoDB) with the runtime read guard of the
///     mesh adapter host (<c>AddRuntimeReadGuard</c>). Adds to <see cref="IdentityCredentialPipelineFixture" /> (a role
///     with one assigned user for the association read) a capture of the guard's structured warnings, a switch for the
///     guard mode and some <c>TestControl</c> entities.
/// </summary>
public class RuntimeReadGuardPipelineFixture : IdentityCredentialPipelineFixture
{
    public const string ControlType = "MeshAdapterIntegrationTest/TestControl";

    public const string ContactType = "MeshAdapterIntegrationTest/SyncedContact";

    public const string ReadingType = "MeshAdapterIntegrationTest/SensorReading";

    /// <summary>A self-reported metering point number that a <see cref="ControlType" /> entity carries as ControlName.</summary>
    public const string MeteringPointNumber = "AT0099980000000000000000000000001";

    public const int ControlCount = 4;

    /// <summary>The guard options every read sees; tests switch <see cref="RuntimeReadGuardOptions.Mode" />.</summary>
    public RuntimeReadGuardOptions GuardOptions { get; } = new();

    /// <summary>Warnings and other entries of the guard's logger, with their structured state.</summary>
    public List<GuardLogEntry> GuardLog { get; } = [];

    protected override async Task InitializeServicesAsync()
    {
        // A closed registration wins over the options monitor AddOctoMeshAdapter binds from configuration.
        Services.AddSingleton<IOptionsMonitor<RuntimeReadGuardOptions>>(new FixedOptionsMonitor(GuardOptions));
        Services.AddLogging(b => b.AddProvider(new GuardLoggerProvider(GuardLog)));

        await base.InitializeServicesAsync();

        var repository = GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(GetService<ICkCacheService>());
        var type = new RtCkId<CkTypeId>(ControlType);
        var inserts = new List<EntityUpdateInfo<RtEntity>>();
        for (var i = 0; i < ControlCount; i++)
        {
            var control = await repository.CreateTransientRtEntityByRtCkIdAsync(type);
            control.SetAttributeValue("ControlName", AttributeValueTypesDto.String,
                i == 0 ? MeteringPointNumber : $"control-{i}");
            inserts.Add(EntityUpdateInfo<RtEntity>.CreateInsert(type, control));
        }

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var result = new OperationResult();
        await repository.ApplyChangesAsync(session, inserts, [], result);
        if (result.HasErrors || result.HasFatalErrors)
        {
            throw new InvalidOperationException("Seeding the controls failed: " +
                                                string.Join(", ", result.Messages.Select(m => m.MessageText)));
        }

        await session.CommitTransactionAsync();
    }

    /// <summary>The number of <see cref="ControlType" /> entities <see cref="EnsureDuplicateSortKeyControlsAsync" /> adds.</summary>
    public const int DuplicateSortKeyCount = 7;

    private bool _duplicateSortKeyControls;

    /// <summary>
    ///     AB#10354: adds <see cref="DuplicateSortKeyCount" /> controls that share one ControlName (a non-unique sort key),
    ///     once per fixture.
    /// </summary>
    public async Task EnsureDuplicateSortKeyControlsAsync()
    {
        if (_duplicateSortKeyControls)
        {
            return;
        }

        var repository = GetSystemContext().GetSystemTenantRepository();
        var type = new RtCkId<CkTypeId>(ControlType);
        for (var i = 0; i < DuplicateSortKeyCount; i++)
        {
            var control = await repository.CreateTransientRtEntityByRtCkIdAsync(type);
            control.SetAttributeValue("ControlName", AttributeValueTypesDto.String, "control-same");
            await InsertAsync(type, control);
        }

        _duplicateSortKeyControls = true;
    }

    /// <summary>The number of users <see cref="EnsurePagingRolesAsync" /> assigns to its second role.</summary>
    public const int PagingRoleUserCount = 5;

    private (string Empty, string Many)? _pagingRoles;

    /// <summary>
    ///     AB#10354: a role without users and a role with <see cref="PagingRoleUserCount" /> assigned users, once per
    ///     fixture.
    /// </summary>
    public async Task<(string Empty, string Many)> EnsurePagingRolesAsync()
    {
        if (_pagingRoles is { } roles)
        {
            return roles;
        }

        var empty = await CreateRoleAsync("PagingEmptyRole");
        var repository = GetSystemContext().GetSystemTenantRepository();
        var roleType = new RtCkId<CkTypeId>(RoleCkTypeId);
        var userType = new RtCkId<CkTypeId>(UserCkTypeId);
        var role = await repository.CreateTransientRtEntityByRtCkIdAsync(roleType);
        role.SetAttributeValue("Name", AttributeValueTypesDto.String, "PagingManyRole");
        role.SetAttributeValue("NormalizedName", AttributeValueTypesDto.String, "PAGINGMANYROLE");
        var inserts = new List<EntityUpdateInfo<RtEntity>> { EntityUpdateInfo<RtEntity>.CreateInsert(roleType, role) };
        var associations = new List<AssociationUpdateInfo>();
        for (var i = 0; i < PagingRoleUserCount; i++)
        {
            var name = $"paging-user-{i}";
            var user = await repository.CreateTransientRtEntityByRtCkIdAsync(userType);
            user.SetAttributeValue("UserName", AttributeValueTypesDto.String, name);
            user.SetAttributeValue("NormalizedUserName", AttributeValueTypesDto.String, name.ToUpperInvariant());
            user.SetAttributeValue("Email", AttributeValueTypesDto.String, $"{name}@example.invalid");
            user.SetAttributeValue("NormalizedEmail", AttributeValueTypesDto.String,
                $"{name}@example.invalid".ToUpperInvariant());
            user.SetAttributeValue("EmailConfirmed", AttributeValueTypesDto.Boolean, true);
            user.SetAttributeValue("PhoneNumberConfirmed", AttributeValueTypesDto.Boolean, false);
            user.SetAttributeValue("TwoFactorEnabled", AttributeValueTypesDto.Boolean, false);
            user.SetAttributeValue("LockoutEnabled", AttributeValueTypesDto.Boolean, true);
            user.SetAttributeValue("AccessFailedCount", AttributeValueTypesDto.Integer, 0);
            user.SetAttributeValue("ResetPasswordOnLogin", AttributeValueTypesDto.Boolean, false);
            inserts.Add(EntityUpdateInfo<RtEntity>.CreateInsert(userType, user));
            associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(userType, user.RtId),
                new RtEntityId(roleType, role.RtId), new RtCkId<CkAssociationRoleId>(AssignedRoleId)));
        }

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var result = new OperationResult();
        await repository.ApplyChangesAsync(session, inserts, associations, result);
        if (result.HasErrors || result.HasFatalErrors)
        {
            throw new InvalidOperationException("Seeding the paging users failed: " +
                                                string.Join(", ", result.Messages.Select(m => m.MessageText)));
        }

        await session.CommitTransactionAsync();
        _pagingRoles = (empty, role.RtId.ToString());
        return _pagingRoles.Value;
    }

    /// <summary>The role of <see cref="EnsureRelatedControlsAsync" />: System/Related, Entity to Entity, N:N.</summary>
    public const string RelatedRoleId = "System/Related";

    private string? _relatedOrigin;

    /// <summary>The number of controls <see cref="EnsureRelatedControlsAsync" /> added so far (0 or 7).</summary>
    public int RelatedControlCount => _relatedOrigin is null ? 0 : 7;

    /// <summary>
    ///     AB#10354: a <see cref="ControlType" /> origin with System/Related targets on both sides, once per fixture:
    ///     outbound to one shared control and three more, inbound from the shared control and two more. The shared control
    ///     is reachable on both ends of the role (a symmetric association). Returns the origin's rtId.
    /// </summary>
    public async Task<string> EnsureRelatedControlsAsync()
    {
        if (_relatedOrigin is { } origin)
        {
            return origin;
        }

        var repository = GetSystemContext().GetSystemTenantRepository();
        var type = new RtCkId<CkTypeId>(ControlType);
        var role = new RtCkId<CkAssociationRoleId>(RelatedRoleId);
        var inserts = new List<EntityUpdateInfo<RtEntity>>();

        async Task<RtEntityId> AddAsync(string name)
        {
            var control = await repository.CreateTransientRtEntityByRtCkIdAsync(type);
            control.SetAttributeValue("ControlName", AttributeValueTypesDto.String, name);
            inserts.Add(EntityUpdateInfo<RtEntity>.CreateInsert(type, control));
            return new RtEntityId(type, control.RtId);
        }

        var originId = await AddAsync("related-origin");
        var sharedId = await AddAsync("related-shared");
        var associations = new List<AssociationUpdateInfo>
        {
            AssociationUpdateInfo.CreateInsert(originId, sharedId, role),
            AssociationUpdateInfo.CreateInsert(sharedId, originId, role)
        };
        for (var i = 0; i < 3; i++)
        {
            associations.Add(AssociationUpdateInfo.CreateInsert(originId, await AddAsync($"related-out-{i}"), role));
        }

        for (var i = 0; i < 2; i++)
        {
            associations.Add(AssociationUpdateInfo.CreateInsert(await AddAsync($"related-in-{i}"), originId, role));
        }

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var result = new OperationResult();
        await repository.ApplyChangesAsync(session, inserts, associations, result);
        if (result.HasErrors || result.HasFatalErrors)
        {
            throw new InvalidOperationException("Seeding the related controls failed: " +
                                                string.Join(", ", result.Messages.Select(m => m.MessageText)));
        }

        await session.CommitTransactionAsync();
        _relatedOrigin = originId.RtId.ToString();
        return _relatedOrigin;
    }

    private string? _archivedTargetsOrigin;

    /// <summary>
    ///     The live (not archived) controls <see cref="EnsureOriginWithArchivedTargetsAsync" /> added so far (0 or 4:
    ///     the origin and its three live targets).
    /// </summary>
    public int ArchivedTargetsLiveControlCount => _archivedTargetsOrigin is null ? 0 : 4;

    /// <summary>The live targets of <see cref="EnsureOriginWithArchivedTargetsAsync" />.</summary>
    public const int ArchivedTargetsLiveTargetCount = 3;

    /// <summary>
    ///     AB#10354, Kassandra: a <see cref="ControlType" /> origin with five outbound System/Related edges, once per
    ///     fixture; two of the targets are archived afterwards, so the origin has five edges but three live targets.
    ///     Returns the origin's rtId.
    /// </summary>
    public async Task<string> EnsureOriginWithArchivedTargetsAsync()
    {
        if (_archivedTargetsOrigin is { } origin)
        {
            return origin;
        }

        var repository = GetSystemContext().GetSystemTenantRepository();
        var type = new RtCkId<CkTypeId>(ControlType);
        var role = new RtCkId<CkAssociationRoleId>(RelatedRoleId);
        var inserts = new List<EntityUpdateInfo<RtEntity>>();

        async Task<RtEntityId> AddAsync(string name)
        {
            var control = await repository.CreateTransientRtEntityByRtCkIdAsync(type);
            control.SetAttributeValue("ControlName", AttributeValueTypesDto.String, name);
            inserts.Add(EntityUpdateInfo<RtEntity>.CreateInsert(type, control));
            return new RtEntityId(type, control.RtId);
        }

        var originId = await AddAsync("archived-origin");
        var associations = new List<AssociationUpdateInfo>();
        for (var i = 0; i < ArchivedTargetsLiveTargetCount; i++)
        {
            associations.Add(AssociationUpdateInfo.CreateInsert(originId, await AddAsync($"archived-live-{i}"), role));
        }

        var archived = new List<RtEntityId>();
        for (var i = 0; i < 2; i++)
        {
            var target = await AddAsync($"archived-gone-{i}");
            archived.Add(target);
            associations.Add(AssociationUpdateInfo.CreateInsert(originId, target, role));
        }

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            var result = new OperationResult();
            await repository.ApplyChangesAsync(session, inserts, associations, result);
            if (result.HasErrors || result.HasFatalErrors)
            {
                throw new InvalidOperationException("Seeding the archived-target controls failed: " +
                                                    string.Join(", ", result.Messages.Select(m => m.MessageText)));
            }

            await session.CommitTransactionAsync();
        }

        using (var session = await repository.GetSessionAsync())
        {
            session.StartTransaction();
            foreach (var target in archived)
            {
                await repository.UpdateOneRtEntityByIdAsync(session, type, target.RtId,
                    new RtEntity(type, target.RtId) { RtState = RtState.Archived });
            }

            await session.CommitTransactionAsync();
        }

        _archivedTargetsOrigin = originId.RtId.ToString();
        return _archivedTargetsOrigin;
    }

    /// <summary>Stores a <c>System/SimpleRtQuery</c> on <see cref="ControlType" /> (no page size of its own).</summary>
    public async Task<string> CreateControlQueryAsync()
    {
        var repository = GetSystemContext().GetSystemTenantRepository();
        var queryType = new RtCkId<CkTypeId>("System/SimpleRtQuery");
        var query = await repository.CreateTransientRtEntityByRtCkIdAsync(queryType);
        query.SetAttributeValue("Name", AttributeValueTypesDto.String, "guard-query-" + Guid.NewGuid().ToString("N")[..8]);
        query.SetAttributeValue("QueryCkTypeId", AttributeValueTypesDto.String, ControlType);
        query.SetAttributeValue("Columns", AttributeValueTypesDto.StringArray, new List<string> { "ControlName" });
        return await InsertAsync(queryType, query);
    }

    /// <summary>Stores a <c>System/AggregationRtQuery</c> (Count of ControlName) on <see cref="ControlType" />.</summary>
    public Task<string> CreateControlAggregationQueryAsync() =>
        CreateControlAggregationQueryAsync("System/AggregationRtQuery", null);

    /// <summary>
    ///     Stores a <c>System/GroupingAggregationRtQuery</c> (Count of ControlName per ControlName) on
    ///     <see cref="ControlType" />: one group per distinct name.
    /// </summary>
    public Task<string> CreateControlGroupingQueryAsync() =>
        CreateControlAggregationQueryAsync("System/GroupingAggregationRtQuery", "ControlName");

    private async Task<string> CreateControlAggregationQueryAsync(string queryTypeId, string? groupingColumn)
    {
        var repository = GetSystemContext().GetSystemTenantRepository();
        var queryType = new RtCkId<CkTypeId>(queryTypeId);
        var query = await repository.CreateTransientRtEntityByRtCkIdAsync(queryType);
        query.SetAttributeValue("Name", AttributeValueTypesDto.String, "guard-agg-" + Guid.NewGuid().ToString("N")[..8]);
        query.SetAttributeValue("QueryCkTypeId", AttributeValueTypesDto.String, ControlType);
        query.SetAttributeValue("Columns", AttributeValueTypesDto.RecordArray, new List<RtRecord>
        {
            new(new RtCkId<CkRecordId>("System/AggregationQueryColumn"), new Dictionary<string, object?>
            {
                ["AttributePath"] = "ControlName",
                ["AggregationType"] = 0 // Count
            })
        });
        if (groupingColumn != null)
        {
            query.SetAttributeValue("GroupingColumns", AttributeValueTypesDto.StringArray,
                new List<string> { groupingColumn });
        }

        return await InsertAsync(queryType, query);
    }

    private async Task<string> InsertAsync(RtCkId<CkTypeId> type, RtEntity entity)
    {
        var repository = GetSystemContext().GetSystemTenantRepository();
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        await repository.InsertOneRtEntityAsync(session, type, entity);
        await session.CommitTransactionAsync();
        return entity.RtId.ToString();
    }

    /// <summary>The parent type of the simulation anchors (no other test of this fixture reads it).</summary>
    public const string SimulationParentType = "MeshAdapterIntegrationTest/SlotBooking";

    /// <summary>The number of <see cref="ReadingType" /> anchors <see cref="EnsureSimulationAnchorsAsync" /> adds.</summary>
    public const int SimulationAnchorCount = 3;

    private bool _simulationAnchors;

    /// <summary>
    ///     AB#11254: <see cref="SimulationAnchorCount" /> <see cref="ReadingType" /> anchors, each with a
    ///     <see cref="SimulationParentType" /> parent over System/Related (any entity may relate), once per fixture - with a read limit of 1
    ///     the anchors need three pages and every anchor needs its parent.
    /// </summary>
    public async Task EnsureSimulationAnchorsAsync()
    {
        if (_simulationAnchors)
        {
            return;
        }

        var repository = GetSystemContext().GetSystemTenantRepository();
        await repository.LoadCacheForTenantAsync(GetService<ICkCacheService>());
        var readingType = new RtCkId<CkTypeId>(ReadingType);
        var parentType = new RtCkId<CkTypeId>(SimulationParentType);
        var role = new RtCkId<CkAssociationRoleId>("System/Related");
        var inserts = new List<EntityUpdateInfo<RtEntity>>();
        var associations = new List<AssociationUpdateInfo>();
        for (var i = 0; i < SimulationAnchorCount; i++)
        {
            var anchor = await repository.CreateTransientRtEntityByRtCkIdAsync(readingType);
            anchor.SetAttributeValue("SerialNumber", AttributeValueTypesDto.String, $"simulation-anchor-{i}");
            inserts.Add(EntityUpdateInfo<RtEntity>.CreateInsert(readingType, anchor));

            var parent = await repository.CreateTransientRtEntityByRtCkIdAsync(parentType);
            parent.SetAttributeValue("SlotKey", AttributeValueTypesDto.String, $"simulation-parent-{i}");
            parent.SetAttributeValue("BookedBy", AttributeValueTypesDto.String, "AB#11254");
            inserts.Add(EntityUpdateInfo<RtEntity>.CreateInsert(parentType, parent));

            associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(readingType, anchor.RtId),
                new RtEntityId(parentType, parent.RtId), role));
        }

        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var result = new OperationResult();
        await repository.ApplyChangesAsync(session, inserts, associations, result);
        if (result.HasErrors || result.HasFatalErrors)
        {
            throw new InvalidOperationException("Seeding the simulation anchors failed: " +
                                                string.Join(", ", result.Messages.Select(m => m.MessageText)));
        }

        await session.CommitTransactionAsync();
        _simulationAnchors = true;
    }

    /// <summary>The meter factory of this host: only its meters are this fixture's guard.</summary>
    public IMeterFactory MeterFactory => GetService<IMeterFactory>();

    public sealed record GuardLogEntry(LogLevel Level, EventId EventId, IReadOnlyDictionary<string, object?> State);

    private sealed class FixedOptionsMonitor(RuntimeReadGuardOptions options) : IOptionsMonitor<RuntimeReadGuardOptions>
    {
        public RuntimeReadGuardOptions CurrentValue => options;

        public RuntimeReadGuardOptions Get(string? name) => options;

        public IDisposable? OnChange(Action<RuntimeReadGuardOptions, string?> listener) => null;
    }

    private sealed class GuardLoggerProvider(List<GuardLogEntry> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith(".RuntimeReadGuard", StringComparison.Ordinal) ||
            categoryName.EndsWith(".RtReadPaging", StringComparison.Ordinal) // AB#10354: the paged-read event
                ? new GuardLogger(sink)
                : NullLogger;

        public void Dispose()
        {
        }

        private static readonly ILogger NullLogger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        private sealed class GuardLogger(List<GuardLogEntry> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var dict = new Dictionary<string, object?>();
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        dict[pair.Key] = pair.Value;
                    }
                }

                lock (sink)
                {
                    sink.Add(new GuardLogEntry(logLevel, eventId, dict));
                }
            }
        }
    }
}
