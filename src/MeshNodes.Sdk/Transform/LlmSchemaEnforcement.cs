namespace Meshmakers.Octo.MeshAdapter.Nodes.Transform;

/// <summary>
/// The values of the node option <c>schemaEnforcement</c> of <see cref="AnthropicAiQueryNodeConfiguration"/> and
/// <see cref="LlmQueryNodeConfiguration"/>: who enforces the <c>jsonSchema</c> of the answer.
/// </summary>
public static class LlmSchemaEnforcement
{
    /// <summary>
    /// The default and the behaviour of every node written before the option existed: the schema is sent to the
    /// provider for constrained decoding (structured outputs) and the answer is validated client-side as well. With
    /// the Anthropic Messages API a schema over its documented limits runs as <see cref="ValidateOnly"/> instead.
    /// </summary>
    public const string Provider = "provider";

    /// <summary>
    /// No schema and no response format go to the provider (initial and repair calls); the schema is still parsed
    /// before the first call and named in the prompt, and the answer goes through the client-side repair, validation
    /// and bounded repair calls.
    /// </summary>
    public const string ValidateOnly = "validateOnly";

    /// <summary>
    /// The canonical spelling of a configured value: <c>null</c> is <see cref="Provider"/>, the comparison ignores
    /// case.
    /// </summary>
    /// <exception cref="ArgumentException">The value is neither of the two; the message lists both.</exception>
    public static string Normalize(string? value)
    {
        if (value == null || string.Equals(value, Provider, StringComparison.OrdinalIgnoreCase))
        {
            return Provider;
        }

        if (string.Equals(value, ValidateOnly, StringComparison.OrdinalIgnoreCase))
        {
            return ValidateOnly;
        }

        throw new ArgumentException(
            $"Unknown schemaEnforcement '{value}'. Use one of: {Provider}, {ValidateOnly}.", nameof(value));
    }
}
