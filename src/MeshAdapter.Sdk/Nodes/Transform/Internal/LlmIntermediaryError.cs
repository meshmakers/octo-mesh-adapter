using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     Tells a provider's own error answer from one of a gateway or ingress in between. An nginx ingress refuses a
///     large request with an HTML 413 page, which the nodes used to report as "Anthropic API error", so the author
///     looked at the wrong system. A provider answers a failure with a JSON
///     error envelope (Anthropic <c>{"type":"error","error":{"type":…,"message":…}}</c>, OpenAI-compatible servers
///     <c>{"error":{…}}</c> or <c>{"error":"…"}</c>, vLLM <c>{"object":"error","message":…,"type":…}</c>, Google's
///     OpenAI-compatible endpoint the same object as the one element of an array); an answer
///     without one comes from something in between, and its
///     message names the host, the status, for 413 the request body size, and at most
///     <see cref="MaxBodyCharacters" /> characters of the answer.
/// </summary>
internal static class LlmIntermediaryError
{
    /// <summary>The most characters of an intermediary's answer that go into the message.</summary>
    internal const int MaxBodyCharacters = 500;

    /// <summary>
    ///     Whether <paramref name="responseBody" /> is a provider's JSON error envelope: an object whose
    ///     <c>error</c> member is an object with a string <c>type</c>, <c>message</c> or <c>code</c> (Anthropic,
    ///     OpenAI), or a string (Ollama); or the error itself at the top level, a string <c>message</c> with a string
    ///     <c>type</c> or <c>"object": "error"</c> (vLLM). An array whose only element is such an object counts too
    ///     (Google's OpenAI-compatible endpoint); an array of several elements does not.
    /// </summary>
    internal static bool IsProviderErrorEnvelope(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!TryGetErrorRoot(document.RootElement, out var root))
            {
                return false;
            }

            if (!root.TryGetProperty("error", out var error))
            {
                return HasString(root, "message") &&
                       (HasString(root, "type") ||
                        (root.TryGetProperty("object", out var kind) && kind.ValueKind == JsonValueKind.String &&
                         kind.GetString() == "error"));
            }

            return error.ValueKind switch
            {
                JsonValueKind.String => true,
                JsonValueKind.Object => HasString(error, "type") || HasString(error, "message") ||
                                        HasString(error, "code"),
                _ => false
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    ///     The object that holds a provider's error: the answer itself when it is an object, or the only element of
    ///     an array of one object; anything else has none.
    /// </summary>
    internal static bool TryGetErrorRoot(JsonElement answer, out JsonElement root)
    {
        root = answer;
        if (answer.ValueKind == JsonValueKind.Array && answer.GetArrayLength() == 1)
        {
            root = answer[0];
        }

        return root.ValueKind == JsonValueKind.Object;
    }

    /// <summary>
    ///     The message for a non-success answer without a provider error envelope: the source
    ///     (<c>gateway/ingress at &lt;host&gt;</c>), the status, for HTTP 413 that the request body of
    ///     <paramref name="requestBodyBytes" /> bytes is too large for it and never reached the provider (for any other
    ///     status the provider may or may not have received the request, e.g. a 502/504 after the upstream answered
    ///     late, so the message does not claim either), and the answer's content type and first
    ///     <see cref="MaxBodyCharacters" /> characters (white space collapsed). The engine masks the registered
    ///     secrets of the execution before the message is logged or stored.
    /// </summary>
    internal static string BuildMessage(string providerName, string host, HttpStatusCode statusCode,
        string? reasonPhrase, long? requestBodyBytes, string? contentType, string? responseBody)
    {
        var code = (int)statusCode;
        var status = string.IsNullOrWhiteSpace(reasonPhrase)
            ? string.Create(CultureInfo.InvariantCulture, $"HTTP {code} {statusCode}")
            : string.Create(CultureInfo.InvariantCulture, $"HTTP {code} {reasonPhrase}");
        var size = requestBodyBytes is { } bytes
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes")
            : "unknown size";

        var message = new StringBuilder();
        if (statusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            message.Append(
                $"The request was refused by a gateway/ingress at {host} ({status}) before it reached " +
                $"{providerName}: the answer has no JSON error of the provider. The request body ({size}) is too " +
                "large for it. Send smaller attachments (e.g. a lower maxImageDimension) or raise the body limit of " +
                "that gateway/ingress. ");
        }
        else
        {
            message.Append(
                $"The request was answered with {status} by a gateway/ingress at {host}, not with a JSON error of " +
                $"{providerName}; whether {providerName} received it is unknown. The request body was {size}. ");
        }

        message.Append(
            $"Response ({(string.IsNullOrWhiteSpace(contentType) ? "no content type" : contentType)}): " +
            Excerpt(responseBody));
        return message.ToString();
    }

    /// <summary>The host of <paramref name="endpoint" />, with its port when it is not the scheme's default.</summary>
    internal static string HostOf(string endpoint)
    {
        return Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            ? uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}"
            : endpoint;
    }

    /// <summary>The answer with white space collapsed, cut to <see cref="MaxBodyCharacters" /> characters.</summary>
    internal static string Excerpt(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return "(empty)";
        }

        var collapsed = new StringBuilder(Math.Min(responseBody.Length, MaxBodyCharacters + 1));
        var lastWasSpace = false;
        foreach (var c in responseBody.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (lastWasSpace)
                {
                    continue;
                }

                collapsed.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                collapsed.Append(c);
                lastWasSpace = false;
            }

            if (collapsed.Length > MaxBodyCharacters)
            {
                break;
            }
        }

        return collapsed.Length > MaxBodyCharacters
            ? collapsed.ToString(0, MaxBodyCharacters - 1) + "…"
            : collapsed.ToString();
    }

    private static bool HasString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String;
    }
}
