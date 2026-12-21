using System.Reflection;
using Meshmakers.Octo.Sdk.MeshAdapter.Leasing;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Leasing;

/// <summary>
///     AB#4924 increment 6, entry criterion 5 — the DI sweep on the <b>mesh adapter</b> side.
/// </summary>
/// <remarks>
///     <para>
///         🔴 <b>Why this has to exist here and not only in the SDK.</b> The SDK's
///         <c>SingletonTenantFreedomSweepTests</c> sweeps the service descriptors the SDK registers.
///         It is structurally blind to everything an adapter repository registers itself — and this
///         repository is where the caches actually are: <c>ICkCacheService</c>, the service-account
///         token cache, the mesh context creator, the HTTP request service's route prefix. A sweep
///         that could not see them would be a green light for exactly the regression it exists to
///         catch.
///     </para>
///     <para>
///         The rule is inverted on purpose: a singleton whose surface mentions a tenant is <b>guilty
///         until somebody has looked at it</b>. Adding one therefore fails the build until a human has
///         written down why it is safe. That is the point — the regression this catches is the one
///         nobody is thinking about six months from now, on a process that by then serves thirty
///         tenants a day instead of one forever.
///     </para>
/// </remarks>
public class MeshAdapterSingletonTenantFreedomSweepTests
{
    /// <summary>
    ///     Singleton types cleared as safe on a leased process, each with the reason.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> ClearedSingletons =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ServiceAccountTokenService"] =
                "Its identity cache is keyed (TenantId, ClientId), so a lookup for tenant B can never "
                + "return tenant A's entry - isolation-safe by construction. The one thing it holds "
                + "that is NOT keyed is the ambient IServiceClientAccessToken, and that is emptied on "
                + "every release by BorrowerIdentityLeaseParticipant.",
            ["MeshContextCreatorService"] =
                "Resolves the tenant repository from pipelineRegistration.TenantId on every call and "
                + "keeps nothing between calls. The CK cache it warms is ICkCacheService, which "
                + "CkModelCacheLeaseParticipant unloads on release.",
            ["IdentityTokenCallerCheck"] =
                "The caller check of the HTTP routes. It compares the token tenant with "
                + "AdapterOptions.DedicatedTenantId, read on every request, which a pool member does not "
                + "set - a member exposes no tenant-prefixed HTTP routes of its own. It keeps no state "
                + "between requests; the tenant it names is a claim name constant.",
            ["BorrowerIdentityLeaseParticipant"] =
                "AB#4924. Holds the borrower credential only as a method parameter for the length of "
                + "EnterLeaseAsync, and empties the token holder on leave. "
                + "BorrowerIdentityLeaseParticipantTests pins both.",
            ["BorrowerDatabaseLeaseParticipant"] =
                "AB#4924. Holds the borrower's database credential only as a method parameter for the "
                + "length of EnterLeaseAsync; what retains it is LeasedDatabaseCredentialSource, "
                + "cleared below. On leave it drops that credential AND evicts the engine's cached "
                + "repository clients for the released tenant's database, so no authenticated "
                + "connection pool survives the release. BorrowerDatabaseLeaseParticipantTests pins "
                + "both edges. NOTE: neither this type nor the source below is flagged by the sweep - "
                + "no member of either mentions a tenant - which is exactly why they are named here "
                + "explicitly rather than left to it.",
            ["LeasedDatabaseCredentialSource"] =
                "AB#4924. DOES retain tenant-scoped state, by design: the credential of the tenant "
                + "currently leased. It is scoped by DATABASE - TryGetCredential answers only for the "
                + "one database the lease named - and it is null between leases, dropped by "
                + "BorrowerDatabaseLeaseParticipant on every release path. Process-wide rather than "
                + "AsyncLocal for the same reason the lease tenant is: the lease arrives on a hub "
                + "callback and executions run on other async chains.",
            ["CkModelCacheLeaseParticipant"] =
                "AB#4924. Exists precisely to unload the released tenant's CK model; it holds no "
                + "state of its own.",
            ["LeasedPipelineWorkItem"] =
                "AB#4924 §9.9 / D4. Resolves the tenant from IAdapterTenantScope on every call and "
                + "keeps nothing between leases: the lease, its pipeline configuration and the "
                + "registration it produces are all locals. It deliberately does NOT read "
                + "LeaseDto.TenantId as its tenant - it checks the lease AGAINST the scope and fails "
                + "the lease on a disagreement, which is the same rule every service around the node "
                + "layer follows since increment 3. The registration it creates is dropped on release "
                + "by PipelineRegistryLeaseParticipant.",
            ["PipelineRegistryLeaseParticipant"] =
                "AB#4924. Exists precisely to drop the released tenant's pipeline registrations - "
                + "which is where the borrower's credentials live once a pipeline is deployed.",
            ["AdapterPoolTenantScope"] =
                "AB#4924. The lease tenant is process-wide by design and null between leases; an "
                + "execution for another tenant is refused. Pinned by AdapterPoolTenantScopeTests in "
                + "the SDK.",
            ["AdapterPoolClient"] =
                "AB#4924. Drives one lease at a time; the lease lives on IAdapterLeaseScope and the "
                + "LeaseDto is a parameter, not a field.",
            ["CkCacheService"] =
                "The CK model cache - the cache concept 4 actually meant (the tenant repository is "
                + "constructed fresh per call, see implementation plan 12.4). Keyed by tenant, so it "
                + "is isolation-safe by construction; the risk it carries is MEMORY, and "
                + "CkModelCacheLeaseParticipant unloads the released tenant on every release.",
            ["SystemContext"] =
                "Constructs a new TenantContext and TenantRepository on every call - there is no "
                + "repository cache (implementation plan 12.4). Its three static attempt guards are "
                + "keyed by tenant and are dropped per lease by CkModelCacheLeaseParticipant via "
                + "InvalidateTenantResolveImportGuards.",
            ["CrateDbConnectionAccess"] =
                "Caches one CrateDB datasource per tenant schema, keyed by the normalised tenant id, "
                + "so a query for tenant B can never reach tenant A's schema. Unbounded across "
                + "leases in the same way the CK cache was before this increment - a sockets/memory "
                + "question, not a leakage one. Noted in the increment 6 report as the next "
                + "candidate for a lease participant if a member ever leases stream-data tenants at "
                + "scale. AB#4924 (database credential) deliberately did NOT give it one: every one "
                + "of those datasources is built from the SAME installation-wide connection string, "
                + "because CrateDB has no per-tenant principal at all - tenants are separated by "
                + "schema, not by credential. Carrying that one credential on the lease would be "
                + "time-scoped and not tenant-scoped, which is the shape of the Mongo mechanism "
                + "without its substance. A pool member is given no stream-data password, so a "
                + "leased pipeline that writes an archive fails to connect rather than reaching "
                + "another tenant's schema. The prerequisite is a per-tenant CrateDB user - the "
                + "stream-data sibling of AB#5255.",
            ["CrateDbStreamDataRepositoryFactory"] =
                "Its only process state is RecomputeProcessState, keyed by the qualified live table "
                + "name (the CrateDB schema is per tenant) and holding staging-table, generation-map "
                + "and reclaim bookkeeping. It has no credential and no tenant field; the tenantId is "
                + "always a method argument. DeleteTenantStateAsync (AB#5967) forgets that table-keyed "
                + "state when the tables are dropped. CrateDB has no per-tenant principal, so there "
                + "is nothing credential-shaped to lease. Same shape as CrateDbConnectionAccess.",
            ["CrateDatabaseClient"] =
                "Derives the schema name from the tenantId ARGUMENT on every call (TenantSchema."
                + "SchemaName(tenantId)); it holds an instance prefix, never a tenant.",
            ["IStreamDataDatabaseManagementClient"] =
                "Factory alias onto CrateDatabaseClient, cleared above.",
            ["DefaultTenantNotifications"] =
                "Tenant lifecycle fan-out. The tenant is a method parameter of every member; nothing "
                + "is retained.",
            ["DistributedTenantNotifications"] =
                "Same as DefaultTenantNotifications, over the message bus instead of in process.",
            ["TenantSetupRetryStore"] =
                "Bookkeeping of failed tenant setups in a system-database collection. Its only "
                + "process state is a one-shot index guard; every read and write takes the tenant as "
                + "an argument.",
            ["DistributedCacheService"] =
                "Resolves the tenant through ITenantResolver per call and keeps nothing. On a pool "
                + "member there is no ambient HTTP tenant to resolve, which is a loud failure rather "
                + "than a wrong answer.",
            ["OctoHttpContextAccessor"] =
                "Reads the tenant off the CURRENT HTTP request and throws when there is none. A pool "
                + "member serves no tenant-addressed HTTP routes, so this cannot answer with a stale "
                + "tenant - it can only fail to answer.",
            ["OctoExceptionHandler"] =
                "AB#8233 / AB#8228. The common-services exception handler holds no tenant state of its "
                + "own: its only field is the process-wide TenantDatabaseUserHealer, which the sweep "
                + "flags by type name. The healer keeps nothing but two per-tenant rate-limit "
                + "timestamp maps (last heal attempt, last pooled-client eviction), keyed by tenant id "
                + "- so a lookup for tenant B can never read tenant A's entry - and holds no credential, "
                + "connection or tenant data. The handler resolves the tenant per call from the failing "
                + "HTTP request and, on a MongoDB authentication failure, evicts that tenant's cached "
                + "repository clients. The only effect of a timestamp that outlives a lease is that a "
                + "repeated eviction for the same tenant is skipped for at most the 15 s eviction "
                + "window. A pool member serves no tenant-addressed HTTP routes, so the handler hardly "
                + "runs there at all; the database lease participant evicts the released tenant's "
                + "clients on every release anyway.",
            ["TenantHierarchyReader"] =
                "Caches (child, ancestor) pairs of the tenant TREE, not tenant data - the same answer "
                + "for every process, with its own bounded eviction. Nothing a lease owns.",
            ["TenantOwnershipConflictTracker"] =
                "AB#8883 (engine-mongodb AB#8796). DOES retain per-tenant state: the ownership "
                + "conflicts seen on resolve (tenant id, database name, owning system database, "
                + "detection time), keyed by normalized tenant id, read only by the health check. "
                + "Keyed, so tenant B never reads tenant A's entry; no credential and no tenant data. "
                + "What must not survive a release is the entry itself - otherwise the member stays "
                + "Degraded for a tenant it no longer serves and its recheck keeps stamping into the "
                + "released tenant's database. It is CLEARED on every release: "
                + "CkModelCacheLeaseParticipant.LeaveLeaseAsync calls "
                + "ISystemContext.InvalidateTenantResolveImportGuards(lease tenant), which removes the "
                + "tenant's conflict. CkModelCacheLeaseParticipantTests pins that call. Its "
                + "system-database marker problem is about the instance's own system database, not "
                + "a tenant.",
            ["TenantDatabaseRegistrationLookup"] =
                "AB#8883 (engine-mongodb AB#8796). Stateless: its fields are the admin repository "
                + "access, the system options and a logger. Every call takes a fresh snapshot of the "
                + "tenant registries on the server and returns it; nothing is kept between calls. Used "
                + "on admin paths (attach, restore, delete, ownership review), not on a lease.",
            ["TenantOwnershipReview"] =
                "AB#8883 (engine-mongodb AB#8796). Stateless: holds the ownership store, the "
                + "registration lookup (cleared above) and a logger; the tenant list is a method "
                + "argument and the result is returned, not kept. Admin operation "
                + "(ISystemContext.ReviewTenantOwnershipAsync), not reached by a lease.",
            ["TenantRegistryReader"] =
                "Cross-tenant guard. Caches one snapshot of the platform tenant REGISTRY (tenant id and parent "
                + "of every registered tenant) for at most 30 s - the same answer for every process and every "
                + "lease, no tenant data and no credential. Nothing a lease owns.",
            ["CrossTenantAccessGuard"] =
                "Cross-tenant guard. Stateless: its fields are the system context, the CK cache service, the "
                + "registry reader and the generation reader (each cleared here), the identity provider and a "
                + "logger. Source tenant, caller, token and the per-execution proof cache are arguments of every "
                + "call and live on the execution's context; the returned access is not kept.",
            ["TenantGenerationReader"] =
                "AB#9022 (common-services AB#8999). DOES retain per-tenant state: the current generation "
                + "of each tenant id it was asked for (the creation time of the tenant's lifecycle record), "
                + "keyed by normalized tenant id, at most 60 s and 1024 tenants, invalidated by the tenant "
                + "events. Keyed, so tenant B never reads tenant A's entry; no credential and no tenant "
                + "data. It is CLEARED on every release: TenantGenerationLeaseParticipant.LeaveLeaseAsync "
                + "calls Invalidate(lease tenant) as the last leave step; a request still in flight for the "
                + "released tenant can refill the entry, and the TTL bounds that. "
                + "TenantGenerationLeaseParticipantTests pins the call.",
            ["TenantGenerationCheck"] =
                "AB#9022 (common-services AB#8999). Flagged only for its field of type "
                + "ITenantGenerationReader (cleared above). Its own state is a log throttle keyed by "
                + "transport, client id, outcome and decision - no tenant in the key, no credential, no "
                + "tenant data; the tenant is a property of the request argument on every call. The "
                + "throttle outlives a lease, so a warning for another tenant with the same client, outcome "
                + "and decision within a minute is not logged again - a suppressed log line, no data.",
            ["TenantGenerationLeaseParticipant"] =
                "AB#9022. Exists precisely to drop the released tenant's cached generation from "
                + "TenantGenerationReader; it holds no state of its own.",
            ["SystemDatabaseMarkerStore"] =
                "AB#8883 (engine-mongodb AB#8672). Stateless: its only field is the admin repository "
                + "access; the database name is a method argument. It reads and writes the marker in "
                + "the instance's SYSTEM database, which is not tenant data. The sweep flags it only "
                + "for the field-name constant SystemTenantIdField.",
            ["RuntimeReadGuardMetrics"] =
                "AB#9824 (engine-mongodb). DOES retain per-tenant state, by design: the cumulative count "
                + "of unbounded runtime-entity reads per (tenant, CK type, node type, mode) series of the "
                + "observable counter octo.engine.runtime_read.unbounded, capped at 2000 series (the rest "
                + "folds into 'other'). Every series carries its tenant as a label, so a read of tenant A "
                + "is never counted as, or visible under, tenant B; no credential, no cache and no tenant "
                + "data, only a number. It is deliberately NOT cleared on release: a cumulative counter "
                + "that restarts at zero would break increase() in Dash0. The sweep flags it for the label "
                + "constant TenantLabel. RuntimeReadGuardTests.Counter_SeriesOfTwoTenants_AreSeparate_"
                + "AndNeverAttributedToTheOther pins the labelling.",
            ["RuntimeReadGuard"] =
                "AB#9824 (engine-mongodb). Listed although it holds no tenant state across a lease, because "
                + "the sweep flags every type with a tenant-named member and cannot see a reset - here the "
                + "reset method ForgetTenant itself. Its only tenant-keyed state is the log throttle for "
                + "reads outside a pipeline node, keyed (tenant, CK type); it is DROPPED on every release: "
                + "CkModelCacheLeaseParticipant.LeaveLeaseAsync calls "
                + "ISystemContext.InvalidateTenantResolveImportGuards(lease tenant), which calls "
                + "RuntimeReadGuard.ForgetTenant. The per-execution 'reported' marks live on the ambient "
                + "RuntimeReadScope of the execution, not on the singleton; the remaining field is the set "
                + "of reported configuration errors (no tenant). RuntimeReadGuardTests.ForgetTenant_"
                + "DropsOnlyThatTenantsThrottle and the mesh adapter's lease integration test pin it.",
            ["TenantAuthorizationMetrics"] =
                "AB#10955 (common-services). Stateless towards tenants: the counter "
                + "octo.tenant_auth.decisions carries outcome, token kind, mode, client id, route template "
                + "and transport as labels - never the tenant id, the user or a token. Its only state is the "
                + "meter, the series budget (a set of those label combinations, at most 1500) and the "
                + "client-id label budget; no tenant in any key, no credential, no tenant data. The sweep "
                + "flags it only for the method name RecordMethodParentTenantAdministration, which counts "
                + "a CK method call granted by the parent-tenant administration rule under the fixed labels "
                + "allowed_parent_admin / method; the tenant is never passed to it.",
        };

    /// <summary>
    ///     Singleton registrations made through a factory, cleared by SERVICE type with a reason.
    /// </summary>
    /// <remarks>
    ///     A factory hides the implementation type, which is exactly what this sweep exists to
    ///     inspect - so it is an offender unless somebody named it here. Both entries below are
    ///     aliases onto an instance that is itself cleared above, which is the only shape that
    ///     deserves the exemption.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, string> ClearedFactorySingletons =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["IAdapterTenantScope"] =
                "Alias onto the single AdapterPoolTenantScope instance, cleared above.",
            ["IAdapterLeaseScope"] =
                "Alias onto the single AdapterPoolTenantScope instance, cleared above.",
            ["IStreamDataDatabaseManagementClient"] =
                "Alias onto the single CrateDatabaseClient instance, cleared above.",
        };

    /// <summary>
    ///     Members whose name mentions a tenant but which are demonstrably not retained state.
    /// </summary>
    private static readonly IReadOnlySet<string> IgnoredMemberNames =
        new HashSet<string>(StringComparer.Ordinal)
        {
            // Method parameters and per-call arguments are not retained state.
            "BeginExecution",
            "BeginLease",
            "EnterLeaseAsync",
            "LeaveLeaseAsync"
        };

    /// <summary>
    ///     🔴 The pool-member composition, which is the one where a retained tenant is a cross-tenant
    ///     read rather than a harmless cache.
    /// </summary>
    [Fact]
    public void EverySingletonOfThePoolMemberCompositionIsCleared()
    {
        var services = new ServiceCollection();
        services.AddOctoMeshAdapterPoolMember();

        var offenders = Sweep(services);

        Assert.True(offenders.Count == 0,
            "A singleton in the mesh adapter's POOL MEMBER composition touches a tenant without "
            + "having been cleared (AB#4924). Decide whether it retains tenant state across leases; "
            + "if it does not, add it to ClearedSingletons with the reason. Offenders: "
            + string.Join("; ", offenders));
    }

    /// <summary>
    ///     The sweep must also see what <c>AddOctoMeshAdapter</c> itself registers — that is where the
    ///     domain singletons are, and a pool member runs all of them.
    /// </summary>
    [Fact]
    public void EveryDomainSingletonOfTheMeshAdapterIsCleared()
    {
        var services = new ServiceCollection();
        services.AddOctoMeshAdapterPoolMember();
        services.AddOctoMeshAdapter();

        var offenders = Sweep(services);

        Assert.True(offenders.Count == 0,
            "A singleton registered by AddOctoMeshAdapter touches a tenant without having been "
            + "cleared (AB#4924). This is the sweep the SDK-side one structurally cannot make: the "
            + "caches live here. Offenders: " + string.Join("; ", offenders));
    }

    /// <summary>
    ///     An allow-list that keeps entries for types that no longer exist stops being read.
    /// </summary>
    [Fact]
    public void TheClearedListHasNoStaleEntries()
    {
        var services = new ServiceCollection();
        services.AddOctoMeshAdapterPoolMember();
        services.AddOctoMeshAdapter();

        var knownNames = services
            .Select(d => d.ImplementationType?.Name ?? d.ImplementationInstance?.GetType().Name)
            .Concat(services.Select(d => d.ServiceType.Name))
            .Where(n => n is not null)
            .ToHashSet(StringComparer.Ordinal)!;

        var stale = ClearedSingletons.Keys
            .Concat(ClearedFactorySingletons.Keys)
            .Where(name => !knownNames.Contains(name))
            .ToList();

        Assert.True(stale.Count == 0,
            "ClearedSingletons names types that the mesh adapter no longer registers: "
            + string.Join(", ", stale));
    }

    private static List<string> Sweep(IServiceCollection services)
    {
        var offenders = new List<string>();

        foreach (var descriptor in services)
        {
            if (descriptor.Lifetime != ServiceLifetime.Singleton)
            {
                continue;
            }

            var implementationType = descriptor.ImplementationType
                                     ?? descriptor.ImplementationInstance?.GetType();
            if (implementationType is null)
            {
                // A factory registration hides its implementation type. It is only interesting here
                // when the SERVICE type itself mentions a tenant — otherwise the graph is full of
                // framework factories (HttpClient, options) that this sweep has nothing to say about.
                if (MentionsATenant(descriptor.ServiceType)
                    && !ClearedFactorySingletons.ContainsKey(descriptor.ServiceType.Name))
                {
                    offenders.Add($"{descriptor.ServiceType.Name}: singleton registered by factory "
                                  + "whose service type mentions a tenant; implementation not inspectable");
                }

                continue;
            }

            if (!MentionsATenant(implementationType))
            {
                continue;
            }

            if (!ClearedSingletons.ContainsKey(implementationType.Name))
            {
                offenders.Add($"{implementationType.Name}: singleton whose surface mentions a tenant "
                              + "and which is not on the cleared list");
            }
        }

        return offenders;
    }

    private static bool MentionsATenant(Type type)
    {
        const BindingFlags members = BindingFlags.Public | BindingFlags.NonPublic
                                                        | BindingFlags.Instance | BindingFlags.Static
                                                        | BindingFlags.DeclaredOnly;

        return type.GetMembers(members)
                   .Where(m => !IgnoredMemberNames.Contains(m.Name))
                   .Any(m => m.Name.Contains("Tenant", StringComparison.OrdinalIgnoreCase))
               || type.GetFields(members)
                   .Any(f => f.FieldType.Name.Contains("Tenant", StringComparison.OrdinalIgnoreCase));
    }
}
