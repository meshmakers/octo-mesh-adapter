using Meshmakers.Octo.MeshAdapter.Nodes.Transform;

namespace MeshAdapter.Sdk.Tests.Nodes.Transform;

/// <summary>The defaults of <c>AnthropicAiQuery@1</c>'s configuration.</summary>
public class AnthropicAiQueryConfigurationTests
{
    [Fact]
    public void DefaultJsonFormatSample_HasTheSameLineEndsOnEveryBuildHost()
    {
        // The default is a raw string literal; a build from a Windows checkout (core.autocrlf) gave it "\r\n",
        // so a pipeline without its own sample sent other prompt bytes than one built on Linux (AB#10031).
        var sample = new AnthropicAiQueryNodeConfiguration().JsonFormatSample;

        Assert.DoesNotContain('\r', sample);
        Assert.Equal(
            "{\n  \"transactionDate\": \"2024-01-15\",\n  \"companyAddress\": \"Main St, City, Country\",\n" +
            "  \"grossTotal\": 1200.00,\n  \"netTotal\": 1000.00,\n  \"taxAmount\": 200.00\n}",
            sample);
    }
}
