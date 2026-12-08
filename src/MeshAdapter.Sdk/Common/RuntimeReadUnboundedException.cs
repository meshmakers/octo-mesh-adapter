using System.Globalization;

using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Common;

/// <summary>
///     AB#8911: a node read refused by the read cap in mode <c>Enforce</c> (<c>RuntimeReadGuard:Mode</c>): the node reads
///     without <c>take</c> and no <c>RuntimeReadGuard:DefaultTake</c> is set, or with a <c>take</c> above the limit
///     (<c>RuntimeReadGuard:MaxResultTake</c>, else <c>RuntimeReadGuard:MaxTake</c>). Nothing was read; the execution
///     fails with <see cref="ErrorCode" />. Never a silent cap.
/// </summary>
public sealed class RuntimeReadUnboundedException : PipelineExecutionException
{
    /// <summary>Stable error code.</summary>
    public const string ErrorCode = "RUNTIME_READ_UNBOUNDED";

    /// <summary>Creates the exception.</summary>
    /// <param name="nodeType">The node type, e.g. <c>GetRtEntitiesByType@1</c>.</param>
    /// <param name="nodePath">The path of the node in the pipeline.</param>
    /// <param name="ckTypeId">The CK type the node reads.</param>
    /// <param name="take">The node's take, or null.</param>
    /// <param name="limit">The limit the take was measured against.</param>
    public RuntimeReadUnboundedException(string nodeType, string nodePath, string ckTypeId, int? take, int? limit)
        : base($"{ErrorCode}: node {nodeType} at {nodePath} reads CK type {ckTypeId} with take {Format(take)}, but the " +
               $"adapter enforces a limit of {Format(limit)} entities per node read (RuntimeReadGuard mode Enforce). " +
               "Give the node a take of at most the limit and page with skip.")
    {
        NodeType = nodeType;
        NodePath = nodePath;
        CkTypeId = ckTypeId;
        Take = take;
        Limit = limit;
    }

    /// <summary>The stable error code, <see cref="ErrorCode" />.</summary>
    public string Code => ErrorCode;

    /// <summary>The node type.</summary>
    public string NodeType { get; }

    /// <summary>The node path.</summary>
    public string NodePath { get; }

    /// <summary>The CK type that was to be read.</summary>
    public string CkTypeId { get; }

    /// <summary>The node's take, or null.</summary>
    public int? Take { get; }

    /// <summary>The enforced limit.</summary>
    public int? Limit { get; }

    private static string Format(int? value) => value switch
    {
        null => "none",
        int.MaxValue => "int.MaxValue",
        _ => value.Value.ToString(CultureInfo.InvariantCulture)
    };
}
