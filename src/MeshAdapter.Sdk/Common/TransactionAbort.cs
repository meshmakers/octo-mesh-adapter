using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Common;

/// <summary>Rolls back the transaction of a write node without hiding the failure the node is handling.</summary>
internal static class TransactionAbort
{
    /// <summary>
    ///     Rolls the transaction back after a refused or failed write. The server may already have aborted it (a
    ///     WriteConflict does), and a failing abort must not hide the refusal the node is handling: the abort failure is
    ///     only logged, the caller rethrows the original exception.
    /// </summary>
    public static async Task QuietlyAsync(IOctoSession? session, INodeContext nodeContext)
    {
        if (session == null)
        {
            return;
        }

        try
        {
            await session.AbortTransactionAsync();
        }
        catch (Exception abortFailure)
        {
            nodeContext.Debug($"Aborting the refused transaction failed: {abortFailure.GetType().Name}");
        }
    }
}
