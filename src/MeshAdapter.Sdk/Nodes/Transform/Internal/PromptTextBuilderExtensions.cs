using System.Text;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     Line breaks of the text sent to a language model (AB#10354): always <c>\n</c>, never
///     <see cref="Environment.NewLine" />, so a prompt is byte-identical on Linux and Windows hosts
///     (<see cref="StringBuilder.AppendLine()" /> writes <c>\r\n</c> on Windows).
/// </summary>
internal static class PromptTextBuilderExtensions
{
    /// <summary>Appends <paramref name="value" /> and a <c>\n</c>.</summary>
    public static StringBuilder AppendLf(this StringBuilder builder, string? value) => builder.Append(value).Append('\n');

    /// <summary>Appends a <c>\n</c>.</summary>
    public static StringBuilder AppendLf(this StringBuilder builder) => builder.Append('\n');
}
