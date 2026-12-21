using System.Security.Cryptography;
using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Meshmakers.Octo.Sdk.SimulationNodes.Generators;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

/// <summary>
/// Backfills historical archive datapoints for the <c>EnergyMeasurement</c> entities that already
/// exist in the rt-model. Does not create entities and does not emit associations.
/// AB#11254: the anchors and their parent metering points are read in bounded pages
/// (<see cref="RtReadPaging" />), never capped or refused - the simulation needs every anchor.
/// </summary>
[NodeConfiguration(typeof(SimulateEnergyMeasurementsNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
internal class SimulateEnergyMeasurementsNode(NodeDelegate next, IMeshEtlContext etlContext,
    RtReadPaging? paging = null) : IPipelineNode
{
    private const string NodeType = "SimulateEnergyMeasurements@1";
    private const int SlotsPerDay = 96;
    private readonly RtReadPaging _paging = paging ?? RtReadPaging.Default;

    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var c = nodeContext.GetNodeConfiguration<SimulateEnergyMeasurementsNodeConfiguration>();

        // AB#4306: the window may be fixed on the node (StartDate / NumDays) or supplied at execution
        // time via the input DataContext (StartDateAttributePath / NumDaysAttributePath) so one
        // parameterised pipeline can generate any requested range on demand. Resolve the effective
        // values here; the path form wins when set.
        var startUtc = DateTime.SpecifyKind(ResolveStartDate(c, dataContext), DateTimeKind.Utc);
        var numDays = ResolveNumDays(c, dataContext);

        var emCkType = new RtCkId<CkTypeId>(c.EnergyMeasurementCkTypeId);
        var meteringPointCkType = new RtCkId<CkTypeId>(c.MeteringPointCkTypeId);
        var producerCkType = new RtCkId<CkTypeId>(c.ProducerCkTypeId);
        var timeRangeRecordId = new RtCkId<CkRecordId>(c.TimeRangeCkRecordId);
        var amountRecordId = new RtCkId<CkRecordId>(c.AmountCkRecordId);
        var roleId = new RtCkId<CkAssociationRoleId>(c.ParentAssociationRoleId);
        var slotDuration = TimeSpan.FromMinutes(15);

        // AB#5028 — scoped: reads and writes tenant business data (energy measurements).
        var session = await etlContext.GetSessionForAsync(c.Identity);
        session.StartTransaction();

        // 1. Load ALL existing EnergyMeasurement entities of the configured type. AB#11254: in bounded pages
        //    (no read with take int.MaxValue, no event 41001) and never capped - every anchor, as before.
        var existingEms = await _paging.ReadAllByTypeAsync(etlContext.TenantRepository, session, emCkType,
            RtEntityQueryOptions.Create(), PagedReadSignal.For(NodeType, nodeContext, etlContext.TenantId, emCkType));

        if (existingEms.Count == 0)
        {
            await session.CommitTransactionAsync();
            nodeContext.Warning(
                $"SimulateEnergyMeasurements: no existing EnergyMeasurement entities of type '{c.EnergyMeasurementCkTypeId}' found — nothing to backfill.");
            dataContext.Set(c.EntityUpdatesOutputPath, new List<EntityUpdateInfo<RtEntity>>(),
                DocumentModes.Extend, ValueKinds.Simple, TargetValueWriteModes.Overwrite);
            await next(dataContext, nodeContext);
            return;
        }

        // 2. Resolve each EM's parent MeteringPoint type via the ParentChild association role.
        //    Outbound from the EM origin returns the parent MeteringPoint as the association target.
        var originRtIds = existingEms.Select(e => e.RtId).ToArray();
        // Navigate outbound from each EM origin via the ParentChild role to its parent
        // MeteringPoint. The target-type constraint must be non-null (the repository looks the type
        // up in the CK cache); the base MeteringPoint type is passed so the concrete Producer /
        // Consumer subtypes are returned. Same 8-arg call shape as GetAssociationTargetsNode.
        // AB#11254: per origin in bounded pages (before: no take at all), never capped.
        var parentResult = await _paging.ReadAllAssociationTargetsAsync(etlContext.TenantRepository, session,
            originRtIds, emCkType, roleId, meteringPointCkType, GraphDirections.Outbound,
            PagedReadSignal.For(NodeType, nodeContext, etlContext.TenantId, meteringPointCkType));

        await session.CommitTransactionAsync();

        // Map EM rtId → parent MeteringPoint CkTypeId (first parent wins).
        var parentTypeByEmRtId = new Dictionary<OctoObjectId, RtCkId<CkTypeId>>();
        foreach (var origin in parentResult)
        {
            var parent = origin.Items.FirstOrDefault();
            if (parent?.CkTypeId != null)
            {
                parentTypeByEmRtId[origin.Origin.RtId] = parent.CkTypeId;
            }
        }

        // 3.-4. Generate datapoints for each existing EM.
        var datapoints = new List<EntityUpdateInfo<RtEntity>>();
        var producerProfileFullName = producerCkType.FullName;
        var emsWithoutParent = 0;

        foreach (var em in existingEms)
        {
            var obisCode = em.GetAttributeStringValueOrDefault("ObisCode", string.Empty);

            var profileIsPv = parentTypeByEmRtId.TryGetValue(em.RtId, out var parentType)
                              && string.Equals(parentType.FullName, producerProfileFullName,
                                  StringComparison.Ordinal);

            if (!parentTypeByEmRtId.ContainsKey(em.RtId))
            {
                emsWithoutParent++;
            }

            // Deterministic per-EM magnitude variation (±~20%) derived from a stable hash of the
            // EM rtId so each channel's curve differs while staying reproducible.
            var magnitude = profileIsPv ? c.ProducerPeakKWp : c.ConsumerDailyKWh;
            magnitude *= MagnitudeFactor(em.RtId);

            for (var day = 0; day < numDays; day++)
            {
                var dayStart = startUtc.AddDays(day);
                var dayOfYear = dayStart.DayOfYear;

                for (var slot = 0; slot < SlotsPerDay; slot++)
                {
                    var from = dayStart.AddTicks(slotDuration.Ticks * slot);
                    var to = from.Add(slotDuration);

                    var amount = profileIsPv
                        ? EnergyProfiles.PvProfileSlot(magnitude, dayOfYear, slot)
                        : EnergyProfiles.LoadProfileSlot(c.LoadProfileSubKey, magnitude, slot);

                    var timeRange = new RtRecord { CkRecordId = timeRangeRecordId };
                    timeRange.SetAttributeValue("From", AttributeValueTypesDto.DateTime, from);
                    timeRange.SetAttributeValue("To", AttributeValueTypesDto.DateTime, to);

                    // Basic/Amount is a record carrying { Value: Double, Unit: Enum<UnitOfMeasure> }.
                    var amountRecord = new RtRecord { CkRecordId = amountRecordId };
                    amountRecord.SetAttributeValue("Value", AttributeValueTypesDto.Double, amount);
                    amountRecord.SetAttributeValue("Unit", AttributeValueTypesDto.Enum, c.AmountUnit);

                    var entity = new RtEntity
                    {
                        CkTypeId = emCkType,
                        RtId = em.RtId,
                        RtWellKnownName = em.RtWellKnownName,
                        RtChangedDateTime = DateTime.UtcNow
                    };
                    entity.SetAttributeValue("TimeRange", AttributeValueTypesDto.Record, timeRange);
                    entity.SetAttributeValue("Amount", AttributeValueTypesDto.Record, amountRecord);
                    entity.SetAttributeValue("ObisCode", AttributeValueTypesDto.String, obisCode);
                    entity.SetAttributeValue("DataQuality", AttributeValueTypesDto.Enum, c.DataQuality);

                    datapoints.Add(EntityUpdateInfo<RtEntity>.CreateInsert(entity));
                }
            }
        }

        if (emsWithoutParent > 0)
        {
            nodeContext.Warning(
                $"SimulateEnergyMeasurements: {emsWithoutParent} EnergyMeasurement(s) had no parent MeteringPoint via role '{c.ParentAssociationRoleId}' — defaulted to the load profile.");
        }

        nodeContext.Debug(
            $"SimulateEnergyMeasurements: produced {datapoints.Count} archive datapoint(s) " +
            $"for {existingEms.Count} existing EnergyMeasurement(s) across {numDays} day(s).");

        // 5. Output ONLY the datapoints. No entity creation, no association updates.
        dataContext.Set(c.EntityUpdatesOutputPath, datapoints, DocumentModes.Extend, ValueKinds.Simple,
            TargetValueWriteModes.Overwrite);

        await next(dataContext, nodeContext);
    }

    /// <summary>
    /// Stable, deterministic per-EM magnitude factor in roughly [0.8, 1.2] derived from a hash of
    /// the EM rtId, so different channels produce different curves while staying reproducible.
    /// </summary>
    private static double MagnitudeFactor(OctoObjectId rtId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rtId.ToString()));
        var fraction = (bytes[0] | (bytes[1] << 8)) / (double)ushort.MaxValue; // [0, 1]
        return 0.8 + (0.4 * fraction);
    }

    // AB#4306: resolve the effective simulation window. The input-path form (StartDateAttributePath /
    // NumDaysAttributePath) wins when set — a parameterised pipeline supplies the range via its
    // ExecutePipelineCommand payload — otherwise the fixed node config is used. Exactly one source
    // must provide a value for each.
    private static DateTime ResolveStartDate(SimulateEnergyMeasurementsNodeConfiguration c, IDataContext dataContext)
    {
        if (!string.IsNullOrWhiteSpace(c.StartDateAttributePath))
        {
            return dataContext.Get<DateTime>(c.StartDateAttributePath);
        }
        return c.StartDate ?? throw new InvalidOperationException(
            "SimulateEnergyMeasurements: neither StartDate nor StartDateAttributePath resolves a value.");
    }

    private static int ResolveNumDays(SimulateEnergyMeasurementsNodeConfiguration c, IDataContext dataContext)
    {
        var numDays = !string.IsNullOrWhiteSpace(c.NumDaysAttributePath)
            ? dataContext.Get<int>(c.NumDaysAttributePath)
            : c.NumDays ?? throw new InvalidOperationException(
                "SimulateEnergyMeasurements: neither NumDays nor NumDaysAttributePath resolves a value.");

        if (numDays <= 0)
        {
            throw new InvalidOperationException(
                $"SimulateEnergyMeasurements: NumDays must be > 0 (got {numDays}).");
        }

        return numDays;
    }
}
