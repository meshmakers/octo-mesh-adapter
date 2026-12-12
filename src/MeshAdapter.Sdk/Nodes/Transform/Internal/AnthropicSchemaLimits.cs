using System.Text.Json.Nodes;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     The documented complexity limits of the Anthropic Messages API for constrained decoding (structured outputs):
///     a request whose schema has more optional or more union-typed properties is refused with HTTP 400.
///     A pure function over the prepared API schema (<see cref="AiJsonSchemaResponseProcessor.BuildApiSchema" />), so
///     the engine can run such a schema validate-only instead of sending it.
/// </summary>
internal static class AnthropicSchemaLimits
{
    /// <summary>The most optional properties (not listed in <c>required</c>) the API compiles.</summary>
    internal const int MaxOptionalProperties = 24;

    /// <summary>The most union-typed properties (a <c>type</c> array or <c>anyOf</c>) the API compiles.</summary>
    internal const int MaxUnionTypedProperties = 16;

    // Keywords whose value is a map from author-chosen names to sub-schemas.
    private static readonly HashSet<string> SchemaMapKeywords =
        ["properties", "patternProperties", "$defs", "definitions", "dependentSchemas"];

    // Keywords whose value is data, never a sub-schema.
    private static readonly HashSet<string> DataKeywords = ["enum", "const", "default", "examples", "required"];

    /// <summary>
    ///     Counts the optional and the union-typed properties over every object schema of
    ///     <paramref name="apiSchema" /> (nested objects, array items and <c>$defs</c> included). A property is
    ///     optional when its object schema does not list it in <c>required</c>; it is union-typed when its schema has
    ///     a <c>type</c> array or <c>anyOf</c>.
    /// </summary>
    internal static SchemaComplexity Count(JsonNode? apiSchema)
    {
        var optional = 0;
        var union = 0;
        Visit(apiSchema);
        return new SchemaComplexity(optional, union);

        void Visit(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject schema:
                    CountProperties(schema);
                    foreach (var (keyword, value) in schema)
                    {
                        if (DataKeywords.Contains(keyword))
                        {
                            continue;
                        }

                        if (SchemaMapKeywords.Contains(keyword) && value is JsonObject map)
                        {
                            // The keys are names chosen by the author: each value is a sub-schema.
                            foreach (var entry in map)
                            {
                                Visit(entry.Value);
                            }

                            continue;
                        }

                        Visit(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Visit(item);
                    }

                    break;
            }
        }

        void CountProperties(JsonObject schema)
        {
            if (schema["properties"] is not JsonObject properties)
            {
                return;
            }

            var required = schema["required"] is JsonArray names
                ? names.Select(name => name is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
                    .OfType<string>()
                    .ToHashSet(StringComparer.Ordinal)
                : [];

            foreach (var (name, property) in properties)
            {
                if (!required.Contains(name))
                {
                    optional++;
                }

                if (property is JsonObject propertySchema &&
                    (propertySchema["type"] is JsonArray || propertySchema.ContainsKey("anyOf")))
                {
                    union++;
                }
            }
        }
    }

    /// <summary>Whether the counts are over a limit; exactly at a limit is still compiled by the API.</summary>
    internal static bool Exceeds(SchemaComplexity complexity)
    {
        return complexity.OptionalProperties > MaxOptionalProperties ||
               complexity.UnionTypedProperties > MaxUnionTypedProperties;
    }
}

/// <summary>The counts <see cref="AnthropicSchemaLimits.Count" /> compares with the API's limits.</summary>
internal readonly record struct SchemaComplexity(int OptionalProperties, int UnionTypedProperties);
