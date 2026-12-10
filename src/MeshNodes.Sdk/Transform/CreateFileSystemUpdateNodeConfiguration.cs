using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// Configuration node object for update a file system object
/// </summary>
[NodeName("CreateFileSystemUpdate", 1)]
public record CreateFileSystemUpdateNodeConfiguration : SourceTargetPathNodeConfiguration
{

    /// <summary>
    /// Identity this node runs as: <c>Caller</c> (default), <c>ServiceAccount</c> (the pipeline's
    /// service account with its full roles, even when a caller is present), or <c>System</c>
    /// (unfiltered, bypasses data permissions). A missing value resolves to <c>Caller</c> so existing
    /// pipelines are unchanged (AB#5127).
    /// </summary>
    [PropertyGroup("Execution", 100)]
    public NodeExecutionIdentity Identity { get; set; } = NodeExecutionIdentity.Caller;
    /// <summary>
    /// The path to the RtEntityId
    /// </summary>
    [PropertyGroup("Entity", 0, "jsonpath")]
    public string? RtIdPath { get; set; }

    /// <summary>
    /// The runtime id of the object
    /// </summary>
    [PropertyGroup("Entity", 1)]
    public OctoObjectId? RtId { get; set; }

    /// <summary>
    /// Kept for compatibility, it changes nothing: the node always writes a new file system item, which gets a new
    /// RtId when it is created; that id, or the one RtId or RtIdPath gives, is used for the item, its folder
    /// association and the result at TargetPath.
    /// </summary>
    [PropertyGroup("Entity", 2)]
    public bool GenerateRtId { get; set; } = false;

    /// <summary>
    /// Gets or sets the file name
    /// </summary>
    [PropertyGroup("Data Mapping", 0)]
    public string? FileName { get; set; } = null!;

    /// <summary>
    /// Gets or sets the path to the file name
    /// </summary>
    [PropertyGroup("Data Mapping", 1, "jsonpath")]
    public string? FileNamePath { get; set; } = null!;

    /// <summary>
    /// When true, the file name will be generated based on the content type if <see cref="FileName"/> and <see cref="FileNamePath"/> are not set
    /// </summary>
    [PropertyGroup("Data Mapping", 2)]
    public bool GenerateFileName { get; set; } = false;

    /// <summary>
    /// Gets or sets the content type of the file
    /// </summary>
    [PropertyGroup("Data Mapping", 3)]
    public string? ContentType { get; set; } = null!;

    /// <summary>
    /// Gets or sets the path to the content type of the file
    /// </summary>
    [PropertyGroup("Data Mapping", 4, "jsonpath")]
    public string? ContentTypePath { get; set; } = null!;

    /// <summary>
    /// Gets or sets the content length of the file
    /// </summary>
    [PropertyGroup("Data Mapping", 5)]
    public long? ContentLength { get; set; } = null!;

    /// <summary>
    /// Gets or sets the path to the content length of the file
    /// </summary>
    [PropertyGroup("Data Mapping", 6, "jsonpath")]
    public string? ContentLengthPath { get; set; } = null!;

    /// <summary>
    /// The path to the RtWellKnownName if available
    /// </summary>
    [PropertyGroup("Entity", 3, "jsonpath")]
    public string? RtWellKnownNamePath { get; set; }

    /// <summary>
    /// Gets or sets the RtWellKnownName of the file system root folder. The root is looked up as
    /// <c>System.Files/FolderRoot</c> first; while a tenant is not migrated yet it falls back to
    /// <c>System.Reporting/FolderRoot</c>. The new file is created with the type family of the root
    /// that was found (<c>System.Files/FileSystemItem</c> or <c>System.Reporting/FileSystemItem</c>).
    /// </summary>
    [PropertyGroup("Entity", 4)]
    public required string RootFolderWellKnownName { get; set; }
}