using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.ExcelImport;

/// <summary>
/// Loads well-known names from the repository.
/// </summary>
public interface IWellKnownNameLoader
{
    /// <summary>
    /// Loads well-known names from the repository based on the provided names and type ID.
    /// </summary>
    /// <param name="wellKnownNames">List of well-known names to load.</param>
    /// <param name="rtCkTypeId">The type ID of the Construction Kit entity to filter by.</param>
    /// <returns>A task that represents the asynchronous operation, containing a collection of <see cref="RtEntity"/>.</returns>
    Task<IDictionary<string, RtEntity>> LoadAsync(
        IEnumerable<string> wellKnownNames,
        RtCkId<CkTypeId> rtCkTypeId);

    /// <summary>
    /// Loads well-known names like <see cref="LoadAsync(IEnumerable{string}, RtCkId{CkTypeId})"/> and names the path of
    /// the calling node in the paged-read event (41101, AB#11213). The default implementation ignores the path.
    /// </summary>
    /// <param name="wellKnownNames">List of well-known names to load.</param>
    /// <param name="rtCkTypeId">The type ID of the Construction Kit entity to filter by.</param>
    /// <param name="nodePath">The path of the node that reads, for the paged-read event.</param>
    /// <returns>A task that represents the asynchronous operation, containing a collection of <see cref="RtEntity"/>.</returns>
    Task<IDictionary<string, RtEntity>> LoadAsync(
        IEnumerable<string> wellKnownNames,
        RtCkId<CkTypeId> rtCkTypeId,
        string nodePath) => LoadAsync(wellKnownNames, rtCkTypeId);
}