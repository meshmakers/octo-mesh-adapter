using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Common;

/// <summary>
///     Reads runtime entities in bounded pages (AB#10354). A node whose configuration has no <c>take</c>, or one above
///     the page size, still returns its complete result, but every read it sends to the engine has a take of at most
///     <see cref="PageSize" />, so the read guard of AB#9824 sees no unbounded read and Enforce (AB#8903) can be
///     switched on without changing tenant pipelines.
///     <para>
///         The page size is <c>RuntimeReadGuard:MaxTake</c> of the adapter - the limit up to which the guard counts a
///         read as bounded (default 1000; a value below 1 falls back to the default, as in the guard). A take at or
///         below the page size is one read with exactly the caller's skip and take, as before. A paged read reads the
///         first page with the counting overload (its total is the total of the result) and the next ones without a
///         count, and stops at a short page, at the caller's take or at the total.
///     </para>
///     <para>
///         Pages are read in a total order: the engine adds the <c>_id</c> tiebreak to every page (AB#8960) except
///         where a legacy-shape index provides the caller's sort; for that case a paged read with a caller sort gets
///         <c>rtId</c> as its last sort key (<see cref="EnsureTiebreak" />), so no entity is returned twice or missed
///         across pages.
///     </para>
///     <para>
///         Large totals stay visible: a read that needed more than one page logs one information event
///         (<see cref="PagedReadEvent" />) with node, pipeline, tenant, CK type, total and pages. It is not the guard's
///         warning.
///     </para>
///     <para>
///         <b>A result is complete or the read fails</b> (AB#11347). <see cref="RuntimeReadCapPolicy" /> decides before
///         the read: in mode <c>Enforce</c> a read without take is refused (<see cref="RuntimeReadUnboundedException" />)
///         or limited, and a limited read fails with <see cref="RuntimeReadLimitExceededException" /> as soon as more
///         entities match than the limit; at most one entity more than the limit is read. In <c>Off</c> and <c>Warn</c>
///         the limits change nothing. Every judged read is reported to the policy when its hits are known.
///     </para>
///     <para>
///         A host that configures mode <c>Enforce</c> but did not register the policy
///         (<c>AddRuntimeReadGuard</c>) gets no silent read without limit: a node read without take or with a take above
///         the page size is refused with <see cref="RuntimeReadUnboundedException" /> and one error (event
///         <see cref="CapPolicyMissingEvent" />) is logged. Exception: association targets have no take and are read
///         complete without a limit there. A configured cap in <c>Warn</c> without the policy is logged
///         once as a warning. A section that cannot be bound never fails a read through the page size: the page size
///         is then the default 1000, as the guard's.
///     </para>
/// </summary>
public sealed class RtReadPaging
{
    /// <summary>The event of a read that needed more than one page.</summary>
    public static readonly EventId PagedReadEvent = new(41101, "MeshAdapter.PagedRuntimeRead");

    /// <summary>
    ///     The read guard section asks for a cap (mode <c>Enforce</c>, or a <c>DefaultTake</c> /
    ///     <c>MaxResultTake</c>) but the host did not register <see cref="RuntimeReadCapPolicy" />.
    /// </summary>
    public static readonly EventId CapPolicyMissingEvent = new(41102, "MeshAdapter.RuntimeReadCapPolicyMissing");

    /// <summary>The sort key that makes every sort total.</summary>
    internal const string TiebreakAttribute = "rtId";

    /// <summary>Paging with the default page size and no log; for nodes created without dependency injection.</summary>
    public static RtReadPaging Default { get; } = new(() => RuntimeReadGuardOptions.DefaultMaxTake,
        NullLogger<RtReadPaging>.Instance);

    private readonly Func<int> _pageSize;
    private readonly ILogger _logger;
    private readonly RuntimeReadCapPolicy? _capPolicy;
    private readonly Func<RuntimeReadGuardOptions>? _options;
    private readonly Func<string, string?>? _rawSetting;
    private int _missingPolicyErrorReported;
    private int _missingPolicyWarningReported;

    /// <summary>
    ///     Creates the paging with the page size of the adapter's read guard options and, when the host registered it
    ///     (<c>AddRuntimeReadGuard</c>), the read cap. Keeps the binary signature of earlier releases for compiled
    ///     callers; without <see cref="IConfiguration" /> the raw <c>RuntimeReadGuard:Mode</c> of a section that cannot
    ///     be bound is not read.
    /// </summary>
    public RtReadPaging(IOptionsMonitor<RuntimeReadGuardOptions> options, ILogger<RtReadPaging> logger,
        RuntimeReadCapPolicy? capPolicy)
        : this(options, logger, capPolicy, null)
    {
    }

    /// <summary>
    ///     Creates the paging with the page size of the adapter's read guard options and, when the host registered it
    ///     (<c>AddRuntimeReadGuard</c>), the read cap. <paramref name="configuration" /> (optional) gives the raw
    ///     <c>RuntimeReadGuard:Mode</c> when the section cannot be bound and the policy is missing.
    /// </summary>
    public RtReadPaging(IOptionsMonitor<RuntimeReadGuardOptions> options, ILogger<RtReadPaging> logger,
        RuntimeReadCapPolicy? capPolicy = null, IConfiguration? configuration = null)
        : this(() => options.CurrentValue.MaxTake, logger, capPolicy, () => options.CurrentValue,
            configuration is null
                ? null
                : key => configuration[RuntimeReadGuardOptions.SectionName + ConfigurationPath.KeyDelimiter + key])
    {
    }

    /// <summary>Creates the paging with a page size source and an optional cap (tests).</summary>
    /// <param name="pageSize">The page size source (may throw: the page size is then the default).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="capPolicy">The read cap, or null when the host did not register it.</param>
    /// <param name="options">The read guard options, read only when <paramref name="capPolicy" /> is null.</param>
    /// <param name="rawSetting">Raw section values by key, read only when <paramref name="options" /> throws.</param>
    internal RtReadPaging(Func<int> pageSize, ILogger logger, RuntimeReadCapPolicy? capPolicy = null,
        Func<RuntimeReadGuardOptions>? options = null, Func<string, string?>? rawSetting = null)
    {
        _pageSize = pageSize;
        _logger = logger;
        _capPolicy = capPolicy;
        _options = options;
        _rawSetting = rawSetting;
    }

    /// <summary>
    ///     The largest take of one read: <c>RuntimeReadGuard:MaxTake</c>, or 1000 when it is below 1 or the section
    ///     cannot be bound (Before, an unbindable section failed every node read, also in Warn).
    /// </summary>
    public int PageSize
    {
        get
        {
            int value;
            try
            {
                value = _pageSize();
            }
            catch
            {
                // The guard reports the unbindable section (event 41002); paging keeps the guard's default bound.
                return RuntimeReadGuardOptions.DefaultMaxTake;
            }

            return value > 0 ? value : RuntimeReadGuardOptions.DefaultMaxTake;
        }
    }

    /// <summary>True when a read with <paramref name="take" /> needs paging: no take, or one above the page size.</summary>
    public bool NeedsPaging(int? take) => take is not { } t || t > PageSize;

    /// <summary>
    ///     Makes the caller's sort total for a paged read: appends <c>rtId</c> (in the direction of the last caller key)
    ///     when there is a caller sort that
    ///     does not contain <c>rtId</c> yet. Without a caller sort the engine orders pages by <c>_id</c>; a geospatial
    ///     filter orders by distance and gets nothing.
    /// </summary>
    public static void EnsureTiebreak(RtEntityQueryOptions queryOptions)
    {
        if (queryOptions.SortOrders is not { Count: > 0 } sortOrders || queryOptions.GeospatialFilters is { Count: > 0 })
        {
            return;
        }

        if (sortOrders.Any(s => string.Equals(s.AttributePath, TiebreakAttribute, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // In the direction of the last caller key, as the engine's own tiebreak (AB#8960): one index {..., attr, _id}
        // then serves the page in either direction.
        var last = sortOrders.Last().SortOrder;
        queryOptions.SortOrder(TiebreakAttribute,
            last == SortOrders.Descending ? SortOrders.Descending : SortOrders.Ascending);
    }

    /// <summary>
    ///     Reads a result of runtime entities (or graph items) in pages. The policy
    ///     (<see cref="RuntimeReadCapPolicy" />, when registered) decides first: in mode Enforce the read may be refused
    ///     with <see cref="RuntimeReadUnboundedException" /> before anything is read, and a read without take fails with
    ///     <see cref="RuntimeReadLimitExceededException" /> when more entities match than the limit (AB#11347). A result
    ///     that is returned is complete, or has the caller's take.
    /// </summary>
    /// <param name="skip">The caller's skip, or null.</param>
    /// <param name="take">The caller's take, or null for all.</param>
    /// <param name="queryOptions">The query options; with paging a tiebreak is added (<see cref="EnsureTiebreak" />).</param>
    /// <param name="readPage">
    ///     Reads one page: skip, take and whether this read must count the total (true for the single read and the
    ///     first page). A counting read returns the total in <see cref="IResultSet{TDocument}.TotalCount" />.
    /// </param>
    /// <param name="signal">Who reads what, for the paged-read event.</param>
    /// <param name="applyCap">
    ///     False for a read whose result must stay complete in every mode: <c>GetRtEntitiesByWellKnownName@1</c> reads
    ///     exactly the entities of the names it was given, and the internal reads of other nodes
    ///     (<see cref="RtReadPagingExtensions" />) need every entity. Such a read is paged, but not judged: it is never
    ///     refused, limited or reported.
    /// </param>
    public async Task<IResultSet<TEntity>> ReadAsync<TEntity>(int? skip, int? take, RtEntityQueryOptions queryOptions,
        Func<int?, int?, bool, Task<IResultSet<TEntity>>> readPage, PagedReadSignal signal, bool applyCap = true)
    {
        var decision = applyCap ? Decide(take, signal) : null;
        var limit = LimitOf(decision);
        if (limit is null && !NeedsPaging(take))
        {
            var single = await readPage(skip, take, true);
            ReportRead(decision, signal, Math.Max(single.TotalCount - (skip ?? 0), 0), 1);
            return single;
        }

        var pageSize = PageSize;
        EnsureTiebreak(queryOptions);

        var offset = skip ?? 0;
        // A limited read has no take of its own: one entity above the limit is enough to fail it.
        long? remaining = limit is { } l ? l + 1L : take;
        var items = new List<TEntity>();
        long totalCount = 0;
        long hits = 0;
        var pages = 0;
        while (true)
        {
            var pageTake = remaining is { } r ? (int)Math.Min(pageSize, r) : pageSize;
            var first = pages == 0;
            var page = await readPage(offset, pageTake, first);
            pages++;
            var pageItems = page.Items.ToList();
            items.AddRange(pageItems);
            if (first)
            {
                totalCount = page.TotalCount;
            }

            // The total of the first page decides; the entities read are the backstop should it be too low.
            hits = Math.Max(totalCount - (skip ?? 0), items.Count);
            if (limit is { } max && hits > max)
            {
                ReportRead(decision, signal, hits, pages);
                throw RuntimeReadLimitExceededException.ForRead(signal, max, hits);
            }

            if (pageItems.Count < pageTake)
            {
                break;
            }

            offset += pageItems.Count;
            remaining -= pageItems.Count;
            // The total of the first page ends the read without an empty last read; a total that contradicts the pages
            // read so far (below them) never ends it early.
            if (remaining is <= 0 || offset == totalCount)
            {
                break;
            }
        }

        Report(signal, totalCount, pages, pageSize);
        ReportRead(decision, signal, hits, pages);
        return new ResultSet<TEntity>(items, totalCount, null, null);
    }

    /// <summary>
    ///     Reads the association targets of several origins in pages per origin: round n reads skip n x page size and
    ///     take page size for every origin whose previous page was full and below its total; the others are not read
    ///     again. The targets of an origin are appended in round order; the origins keep the order of the first round
    ///     and the total of their first page. With a caller sort, <c>rtId</c> is added as the last key
    ///     (<see cref="EnsureTiebreak" />). Without one, origins whose targets fit into one page keep the association
    ///     order of the former single read; an origin that needs more pages is read again from the start in
    ///     <c>rtId</c> order, because the association order is not total and skip-based pages could repeat or miss a
    ///     target.
    /// </summary>
    /// <param name="originRtIds">The origins.</param>
    /// <param name="queryOptions">The query options of the targets.</param>
    /// <param name="readRound">Reads one round of one direction for the given origins with skip and take per origin.</param>
    /// <param name="signal">Who reads what, for the paged-read event.</param>
    public Task<IReadOnlyList<PagedOriginResult>> ReadPerOriginAsync(IReadOnlyCollection<OctoObjectId> originRtIds,
        RtEntityQueryOptions queryOptions,
        Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>> readRound,
        PagedReadSignal signal) =>
        ReadPerOriginAsync(originRtIds, queryOptions, [readRound], signal);

    /// <summary>
    ///     Reads the association targets of several origins in pages per origin and direction, then merges the
    ///     directions per origin exactly as the engine merges <c>GraphDirections.Any</c> (inbound, then outbound). Every
    ///     direction is read on its own in rounds, so a full page of one direction is never hidden behind the other
    ///     (the engine's <c>Any</c> read returns up to two pages per origin in one result). With more than one direction
    ///     the merge follows the engine: the origins in the order of the first direction, then those only a later one
    ///     has; per origin the targets of the first direction, then those of the later ones, each target (by RtId) once;
    ///     the total is the sum of the directions' totals. With one direction the result is that direction's, unchanged.
    /// </summary>
    /// <param name="originRtIds">The origins.</param>
    /// <param name="queryOptions">The query options of the targets.</param>
    /// <param name="readRounds">Per direction, in merge order: reads one round with skip and take per origin.</param>
    /// <param name="signal">Who reads what, for the paged-read event.</param>
    public Task<IReadOnlyList<PagedOriginResult>> ReadPerOriginAsync(
        IReadOnlyCollection<OctoObjectId> originRtIds, RtEntityQueryOptions queryOptions,
        IReadOnlyList<Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>>>
            readRounds,
        PagedReadSignal signal) =>
        ReadPerOriginAsync(originRtIds, queryOptions, readRounds, signal, null);

    /// <summary>
    ///     As <see cref="ReadPerOriginAsync(IReadOnlyCollection{OctoObjectId}, RtEntityQueryOptions, IReadOnlyList{Func{IReadOnlyCollection{OctoObjectId}, int, int, Task{IMultipleOriginResultSet{RtEntity}}}}, PagedReadSignal)" />,
    ///     judged by the policy (AB#11347): in mode Enforce the read fails with
    ///     <see cref="RuntimeReadLimitExceededException" /> when one origin has more targets than the limit, all
    ///     directions together. Only for a node whose author decides about the result
    ///     (<c>GetAssociationTargets@1</c>); internal reads that need every target use the method without limit.
    /// </summary>
    internal Task<IReadOnlyList<PagedOriginResult>> ReadPerOriginWithLimitAsync(
        IReadOnlyCollection<OctoObjectId> originRtIds, RtEntityQueryOptions queryOptions,
        IReadOnlyList<Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>>>
            readRounds,
        PagedReadSignal signal) =>
        ReadPerOriginAsync(originRtIds, queryOptions, readRounds, signal, _capPolicy?.DecidePerOrigin());

    private async Task<IReadOnlyList<PagedOriginResult>> ReadPerOriginAsync(
        IReadOnlyCollection<OctoObjectId> originRtIds, RtEntityQueryOptions queryOptions,
        IReadOnlyList<Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>>>
            readRounds,
        PagedReadSignal signal, RuntimeReadCapDecision? decision)
    {
        var limit = LimitOf(decision);
        var pageSize = PageSize;
        EnsureTiebreak(queryOptions);

        var reads = 0;
        var paged = false;
        var directions = new List<List<PagedOriginResult>>();
        foreach (var readRound in readRounds)
        {
            var (results, rounds) = await ReadDirectionAsync(originRtIds, queryOptions, readRound, pageSize,
                limit);
            reads += rounds;
            EnsureWithinLimit(results, limit, decision, signal, reads);
            directions.Add(results);
            paged |= rounds > 1;
        }

        var merged = directions.Count == 1 ? directions[0] : Merge(directions);
        EnsureWithinLimit(merged, limit, decision, signal, reads);
        // Only a read that needed more than one page in a direction is a paged read: one read per direction of
        // GraphDirections.Any is not. The total of the event is the sum of the origins' totals, not the targets read.
        if (paged)
        {
            Report(signal, merged.Sum(r => r.TotalCount), reads, pageSize);
        }

        var largest = merged.MaxBy(r => r.Items.Count);
        ReportRead(decision, signal, largest?.Items.Count ?? 0, paged ? reads : 1, largest?.Origin.RtId.ToString());
        return merged;
    }

    private void EnsureWithinLimit(List<PagedOriginResult> results, int? limit, RuntimeReadCapDecision? decision,
        PagedReadSignal signal, int reads)
    {
        if (limit is not { } max || results.Find(r => r.Items.Count > max) is not { } exceeded)
        {
            return;
        }

        var origin = exceeded.Origin.RtId.ToString();
        ReportRead(decision, signal, exceeded.Items.Count, reads, origin);
        throw RuntimeReadLimitExceededException.ForOrigin(signal, max, exceeded.Items.Count, origin);
    }

    /// <summary>
    ///     Reads one direction in rounds. Round 0 reads every origin with the caller's options. Without a caller sort
    ///     the association order is not total, so skip-based pages could repeat or miss a target: the origins that need
    ///     more than one page are read again from the start in <c>rtId</c> order (the sort is added to
    ///     <paramref name="queryOptions" /> for those rounds and removed afterwards). Origins whose targets fit into one
    ///     page keep the association order of the former single read. With <paramref name="limit" /> an origin is read up
    ///     to one target above it, and the method returns as soon as one origin is above it; the caller fails the read.
    /// </summary>
    private static async Task<(List<PagedOriginResult> Results, int Rounds)> ReadDirectionAsync(
        IReadOnlyCollection<OctoObjectId> originRtIds, RtEntityQueryOptions queryOptions,
        Func<IReadOnlyCollection<OctoObjectId>, int, int, Task<IMultipleOriginResultSet<RtEntity>>> readRound,
        int pageSize, int? limit)
    {
        var results = new List<PagedOriginResult>();
        var byOrigin = new Dictionary<OctoObjectId, PagedOriginResult>();
        IReadOnlyCollection<OctoObjectId> pending = originRtIds;
        var unsorted = queryOptions.SortOrders is not { Count: > 0 };
        SortOrderItem? addedTiebreak = null;
        var round = 0;
        var offset = 0;
        try
        {
            while (pending.Count > 0)
            {
                var roundTake = limit is { } max ? (int)Math.Min(pageSize, max + 1L - offset) : pageSize;
                var next = await ReadRoundAsync(pending, offset, roundTake, round == 0);
                round++;
                offset += roundTake;
                if (limit is { } most && results.Exists(r => r.Items.Count > most))
                {
                    break;
                }

                if (round == 1 && unsorted && next.Count > 0)
                {
                    // Every origin still pending needs more than one page: start it again in rtId order.
                    queryOptions.SortOrder(TiebreakAttribute, SortOrders.Ascending);
                    addedTiebreak = queryOptions.SortOrders!.Last();
                    foreach (var origin in next)
                    {
                        byOrigin[origin].Items.Clear();
                    }

                    offset = 0;
                }

                pending = next;
            }
        }
        finally
        {
            if (addedTiebreak is not null)
            {
                queryOptions.SortOrders!.Remove(addedTiebreak);
            }
        }

        // Every origin was read to its end, so its total is the number of targets read - the total of the former
        // unbounded read. The engine's totals of a bounded read cannot be used: with a sort its optimized path counts
        // the edges, including edges to archived or missing targets.
        foreach (var result in results)
        {
            result.TotalCount = result.Items.Count;
        }

        return (results, round);

        async Task<HashSet<OctoObjectId>> ReadRoundAsync(IReadOnlyCollection<OctoObjectId> origins, int skip,
            int take, bool firstRound)
        {
            var requested = origins as HashSet<OctoObjectId> ?? origins.ToHashSet();
            var roundResult = await readRound(origins, skip, take);
            var next = new HashSet<OctoObjectId>();
            foreach (var (key, page) in roundResult)
            {
                if (!requested.Contains(key.RtId))
                {
                    // An origin this round did not ask for: nothing to merge it into.
                    continue;
                }

                var pageItems = page.Items.ToList();
                if (!byOrigin.TryGetValue(key.RtId, out var result))
                {
                    if (!firstRound)
                    {
                        continue;
                    }

                    result = new PagedOriginResult(key, page.TotalCount);
                    byOrigin[key.RtId] = result;
                    results.Add(result);
                }

                result.Items.AddRange(pageItems);
                // A full page is followed by the next one unless the origin's total says it is complete (a total that
                // contradicts a full page never ends the read early).
                if (pageItems.Count == take && result.Items.Count != result.TotalCount)
                {
                    next.Add(key.RtId);
                }
            }

            return next;
        }
    }

    /// <summary>The engine's merge of the directions of <c>GraphDirections.Any</c>, on the complete targets.</summary>
    private static List<PagedOriginResult> Merge(IReadOnlyList<List<PagedOriginResult>> directions)
    {
        var merged = new List<PagedOriginResult>();
        var byOrigin = new Dictionary<OctoObjectId, (PagedOriginResult Result, HashSet<OctoObjectId> Seen)>();
        foreach (var direction in directions)
        {
            foreach (var result in direction)
            {
                if (!byOrigin.TryGetValue(result.Origin.RtId, out var entry))
                {
                    entry = (new PagedOriginResult(result.Origin, 0), []);
                    byOrigin[result.Origin.RtId] = entry;
                    merged.Add(entry.Result);
                }

                entry.Result.TotalCount += result.TotalCount;
                var seen = entry.Seen;
                entry.Result.Items.AddRange(result.Items.Where(target => seen.Add(target.RtId)));
            }
        }

        return merged;
    }

    /// <summary>
    ///     The policy's decision for a read with <paramref name="take" />, or null without a policy; throws
    ///     <see cref="RuntimeReadUnboundedException" /> when the read is refused (mode Enforce).
    /// </summary>
    internal RuntimeReadCapDecision? Decide(int? take, PagedReadSignal signal)
    {
        if (_capPolicy is null)
        {
            CheckWithoutPolicy(take, signal);
            return null;
        }

        // The reads below fail above the limit of a limited read, so this host declares that it handles the outcome.
        var decision = _capPolicy.Apply(signal.TenantId, signal.CkTypeId, signal.NodeType, signal.NodePath, take,
            handlesLimited: true);
        return decision.Outcome == RuntimeReadCapOutcome.Refused
            ? throw new RuntimeReadUnboundedException(signal.NodeType, signal.NodePath, signal.CkTypeId, take,
                decision.Limit)
            : decision;
    }

    /// <summary>The limit of a read the policy limited, else null.</summary>
    private static int? LimitOf(RuntimeReadCapDecision? decision) =>
        decision is { Outcome: RuntimeReadCapOutcome.Limited } ? decision.Limit : null;

    private void ReportRead(RuntimeReadCapDecision? decision, PagedReadSignal signal, long hits, int pages,
        string? origin = null)
    {
        if (decision is not null)
        {
            _capPolicy?.Report(decision, signal.TenantId, signal.CkTypeId, signal.NodeType, signal.NodePath, hits, pages,
                origin);
        }
    }

    /// <summary>
    ///     The host did not register <see cref="RuntimeReadCapPolicy" />. Without options (nodes created
    ///     without dependency injection) nothing changes. With mode <c>Enforce</c> - from the options, or from the raw
    ///     <c>Mode</c> when the section cannot be bound - a read without take or with a take above the page size is
    ///     refused (fail-closed, never a silent read without limit) and one error is logged; a take of at most the page
    ///     size runs. A <c>DefaultTake</c> or <c>MaxResultTake</c> in another mode is logged once as a warning: it is not
    ///     applied.
    /// </summary>
    private void CheckWithoutPolicy(int? take, PagedReadSignal signal)
    {
        if (_options is null)
        {
            return;
        }

        string? modeText;
        var capsConfigured = false;
        try
        {
            var options = _options();
            modeText = options.Mode;
            capsConfigured = options.DefaultTake is not null || options.MaxResultTake is not null;
        }
        catch
        {
            modeText = ReadRaw(nameof(RuntimeReadGuardOptions.Mode));
        }

        if (IsEnforce(modeText))
        {
            var pageSize = PageSize;
            ReportMissingPolicy(ref _missingPolicyErrorReported, () => _logger.LogError(CapPolicyMissingEvent,
                "RuntimeReadGuard mode Enforce is configured, but the host did not register the read cap " +
                "(AddRuntimeReadGuard): node reads without take or with a take above {PageSize} are refused " +
                "({ErrorCode}). Register the read guard in the host.", pageSize, RuntimeReadUnboundedException.ErrorCode));
            if (take is not { } t || t < 0 || t == int.MaxValue || t > pageSize)
            {
                throw new RuntimeReadUnboundedException(signal.NodeType, signal.NodePath, signal.CkTypeId, take,
                    pageSize);
            }

            return;
        }

        if (capsConfigured)
        {
            ReportMissingPolicy(ref _missingPolicyWarningReported, () => _logger.LogWarning(CapPolicyMissingEvent,
                "RuntimeReadGuard DefaultTake or MaxResultTake is configured, but the host did not register the read " +
                "cap (AddRuntimeReadGuard): node reads are not judged by them. Register the read guard in the host."));
        }
    }

    private static bool IsEnforce(string? modeText)
    {
        var text = modeText?.Trim();
        // The guard's rule: only a plain name (no numbers, no comma lists), case ignored.
        return !string.IsNullOrEmpty(text) && text.All(char.IsLetter) &&
               string.Equals(text, nameof(RuntimeReadGuardMode.Enforce), StringComparison.OrdinalIgnoreCase);
    }

    private string? ReadRaw(string key)
    {
        try
        {
            return _rawSetting?.Invoke(key);
        }
        catch
        {
            return null;
        }
    }

    private static void ReportMissingPolicy(ref int reported, Action log)
    {
        if (Interlocked.Exchange(ref reported, 1) != 0)
        {
            return;
        }

        try
        {
            log();
        }
        catch
        {
            // Observability only.
        }
    }

    private void Report(PagedReadSignal signal, long totalCount, int pages, int pageSize)
    {
        if (pages <= 1)
        {
            return;
        }

        try
        {
            _logger.LogInformation(PagedReadEvent,
                "Paged runtime-entity read on CK type {CkTypeId} in tenant {TenantId}: {TotalCount} entities in " +
                "{Pages} reads of at most {PageSize}; node {NodeType} at {NodePath}, pipeline {PipelineId}. Each read was " +
                "bounded; the whole result was loaded into the adapter.",
                signal.CkTypeId, signal.TenantId, totalCount, pages, pageSize, signal.NodeType, signal.NodePath,
                RuntimeReadScope.Current?.Execution?.PipelineId ?? "unknown");
        }
        catch
        {
            // Observability only: a failing log never fails the read.
        }
    }
}

/// <summary>Who reads what: the properties of the paged-read event of <see cref="RtReadPaging" />.</summary>
/// <param name="NodeType">The node type, e.g. <c>GetRtEntitiesByType@1</c>.</param>
/// <param name="NodePath">The path of the node in the pipeline.</param>
/// <param name="TenantId">The tenant that is read.</param>
/// <param name="CkTypeId">The CK type that is read (for association reads the target type).</param>
public sealed record PagedReadSignal(string NodeType, string NodePath, string TenantId, string CkTypeId)
{
    /// <summary>Creates the signal of a node.</summary>
    public static PagedReadSignal For(string nodeType, INodeContext nodeContext, string tenantId, object ckTypeId) =>
        new(nodeType, nodeContext.NodePath.ToString(), tenantId, ckTypeId.ToString() ?? string.Empty);
}

/// <summary>The merged targets of one origin of <c>RtReadPaging.ReadPerOriginAsync</c>.</summary>
public sealed class PagedOriginResult
{
    internal PagedOriginResult(RtEntityId origin, long totalCount)
    {
        Origin = origin;
        TotalCount = totalCount;
    }

    /// <summary>The origin.</summary>
    public RtEntityId Origin { get; }

    /// <summary>
    ///     The total of the origin's targets, from its first page (with several directions the sum of their totals).
    /// </summary>
    public long TotalCount { get; internal set; }

    /// <summary>The targets of every page, in page order.</summary>
    public List<RtEntity> Items { get; } = [];
}
