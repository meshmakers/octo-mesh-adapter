using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Common;

/// <summary>
///     A batch of <c>ApplyChanges@2</c> deletes an entity and then updates or replaces it. The two contradict each other,
///     and the node does not guess which one was meant: it refuses the whole batch before anything of it is written.
///     Safe to match on <see cref="ErrorCode" /> in a client.
/// </summary>
public sealed class ApplyChangesDeleteThenUpdateException : PipelineExecutionException
{
    /// <summary>Stable error code.</summary>
    public const string ErrorCode = "APPLY_CHANGES_DELETE_THEN_UPDATE";

    /// <summary>How many entities the message names; <see cref="Entities" /> always holds all of them.</summary>
    private const int MaxNamedEntities = 20;

    /// <summary>Creates the exception.</summary>
    /// <param name="nodePath">The path of the node in the pipeline.</param>
    /// <param name="entities">The entities the batch deletes and then updates or replaces.</param>
    public ApplyChangesDeleteThenUpdateException(string nodePath, IReadOnlyList<RtEntityId> entities)
        : base($"[{nodePath}]: {ErrorCode}: the batch deletes and then updates or replaces the same entity: " +
               $"{Describe(entities)}. Nothing of the batch was written. Send only the delete or only the other " +
               "change: a deleted entity cannot be changed, also not by a later batch.")
    {
        Entities = entities;
    }

    /// <summary>The stable error code, <see cref="ErrorCode" />.</summary>
    public string Code => ErrorCode;

    /// <summary>
    ///     The entities the batch deletes and then updates or replaces, in the order of the batch, with the CK type the
    ///     delete names (the later change may name a base or derived type of it).
    /// </summary>
    public IReadOnlyList<RtEntityId> Entities { get; }

    private static string Describe(IReadOnlyList<RtEntityId> entities)
    {
        var named = string.Join(", ", entities.Take(MaxNamedEntities).Select(e => $"{e.CkTypeId}@{e.RtId}"));
        return entities.Count > MaxNamedEntities
            ? $"{named} and {entities.Count - MaxNamedEntities} more"
            : named;
    }
}
