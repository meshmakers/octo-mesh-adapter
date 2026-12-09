using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// Configuration for node GenerateReport that generates a report and stores it to the file system
/// </summary>
[NodeName("GenerateAndStoreReport", 1)]
public record GenerateAndStoreReportNodeConfiguration : TargetPathNodeConfiguration
{
    /// <summary>
    /// The uri of the folder in the file system where the report should be stored, e.g., /demo under the root folder of Reports.
    /// </summary>
    [PropertyGroup("Paths", 2)]
    public string? FileSystemFolderUri { get; set; } = "/";

    /// <summary>
    /// The uri of the report definition, e.g. /demo/report.trdp under the root folder of Report definitions.
    /// </summary>
    [PropertyGroup("Paths", 3)]
    public string? ReportDefinitionUri { get; set; }

    /// <summary>
    /// The prefix of the report file name, e.g. 'report-'. To the prefix the date and time are added in format yyyyMMdd-HHmmssFFF
    /// </summary>
    [PropertyGroup("Output", 0)]
    public string? ReportFileNamePrefix { get; set; }

    /// <summary>
    /// The output format of the generated report: <c>Pdf</c>, <c>PdfA</c>, <c>Xlsx</c> or <c>Docx</c> (case-insensitive).
    /// Left out or null it is <c>Pdf</c> and the request carries no format parameter, exactly as before this property existed.
    /// For any other format the report service must confirm exactly that format in its answer; otherwise the node fails
    /// the pipeline execution (an older report service ignores the request and stores a PDF).
    /// <para>
    /// Nullable on purpose: the pipeline definition deserializer (YamlDotNet) lets a key that is present and null
    /// overwrite a property initializer; null reads as "unset" and means <c>Pdf</c>.
    /// </para>
    /// </summary>
    [PropertyGroup("Output", 1)]
    public ReportOutputFormatDto? OutputFormat { get; set; }

    /// <summary>
    /// The (optional) runtime id of an entity that is set related to the report comes with <see cref="RelatedRtId"/> or <see cref="RelatedRtIdPath"/>.
    /// </summary>
    [PropertyGroup("Entity", 0, "jsonpath")]
    public string? RelatedRtIdPath { get; set; }

    /// <summary>
    /// The (optional) runtime id of an entity that is set related to the report comes with <see cref="RelatedCkTypeId"/> or <see cref="RelatedCkTypeIdPath"/>.
    /// </summary>
    [PropertyGroup("Entity", 1)]
    public OctoObjectId? RelatedRtId { get; set; }


    /// <summary>
    /// Optional CkTypeId of related CkTypeId, comes with <see cref="RelatedRtId"/> or <see cref="RelatedRtIdPath"/>.
    /// </summary>
    [PropertyGroup("Entity", 2, "ckTypeSelector")]
    public RtCkId<CkTypeId>? RelatedCkTypeId { get; set; }

    /// <summary>
    /// Optional path to the CkTypeId of the related CkTypeId, comes with <see cref="RelatedRtId"/> or <see cref="RelatedRtIdPath"/>.
    /// </summary>
    [PropertyGroup("Entity", 3, "jsonpath")]
    public string? RelatedCkTypeIdPath { get; set; }

    /// <summary>
    /// Path parameters to be replaced in the URL
    /// </summary>
    [PropertyGroup("Data Mapping", 0)]
    public List<HttpPathParameter> ReportParameters { get; set; } = new();
}