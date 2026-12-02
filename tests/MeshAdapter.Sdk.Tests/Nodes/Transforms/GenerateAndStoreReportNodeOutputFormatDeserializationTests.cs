using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Transforms;

/// <summary>
///     The pipeline definition deserializer is strict (YamlDotNet): the optional <c>outputFormat</c> key must read by
///     name, may be left out (existing pipelines) and may be null.
/// </summary>
public class GenerateAndStoreReportNodeOutputFormatDeserializationTests
{
    private static async Task<GenerateAndStoreReportNodeConfiguration> DeserializeAsync(string outputFormatLine)
    {
        var services = new ServiceCollection();
        var builder = services.AddDataPipelineSerializer();
        builder.RegisterNode(typeof(GenerateAndStoreReportNode));
        var serializer = services.BuildServiceProvider().GetRequiredService<IPipelineConfigurationSerializer>();

        var root = await serializer.DeserializeAsync(
            $"""
             transformations:
               - type: GenerateAndStoreReport@1
                 targetPath: $.report
                 reportDefinitionUri: /billing.trdp
                 fileSystemFolderUri: /
                 reportFileNamePrefix: bill-
                 {outputFormatLine}
             """);
        return root.Transformations!.OfType<GenerateAndStoreReportNodeConfiguration>().Single();
    }

    [Theory]
    [InlineData("outputFormat: Pdf", ReportOutputFormatDto.Pdf)]
    [InlineData("outputFormat: PdfA", ReportOutputFormatDto.PdfA)]
    [InlineData("outputFormat: Xlsx", ReportOutputFormatDto.Xlsx)]
    [InlineData("outputFormat: Docx", ReportOutputFormatDto.Docx)]
    public async Task TheFormatNames_Deserialize(string line, ReportOutputFormatDto expected)
    {
        Assert.Equal(expected, (await DeserializeAsync(line)).OutputFormat);
    }

    [Theory]
    [InlineData("# no outputFormat key")]
    [InlineData("outputFormat: null")]
    public async Task ALeftOutOrNullFormat_ReadsAsUnset(string line)
    {
        Assert.Null((await DeserializeAsync(line)).OutputFormat);
    }

    [Fact]
    public async Task AnUnknownFormat_IsRefusedAtDeserialization()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => DeserializeAsync("outputFormat: Odt"));

        Assert.Contains("Odt", ex.Message);
    }
}
