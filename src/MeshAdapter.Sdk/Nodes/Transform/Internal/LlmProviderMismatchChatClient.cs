using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Microsoft.Extensions.AI;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     The chat client of <c>LlmQuery@1</c> at a configured endpoint (the AiConfiguration's <c>baseUrl</c> or
///     <c>providerEndpoint</c>). The wire protocol is the node option <c>provider</c>; when it does not match the
///     endpoint's API, the endpoint answers that the path is not there (HTTP 404 or 405). That failure is reported
///     with the node option and the endpoint's host, so the author fixes the option instead of the key, and with a
///     hint on the path of the Endpoint URL (an OpenAI-compatible endpoint usually ends in /v1). The path itself is
///     not printed. A 404 whose provider error envelope says the model is not known (e.g. a typo in the model name
///     against an OpenAI-compatible server) is no mismatch and passes unchanged, so the provider's own answer names
///     the cause. Only the envelope the inner client read decides, never the text of the whole message (which also
///     names the host). Nothing is retried; every other failure passes unchanged.
/// </summary>
internal sealed partial class LlmProviderMismatchChatClient(IChatClient inner, LlmProvider provider, Uri baseUrl)
    : DelegatingChatClient(inner)
{
    /// <summary>
    ///     The key under which the inner chat clients put the provider's error envelope (the response body of a
    ///     non-success answer that is one) into <see cref="Exception.Data" />.
    /// </summary>
    internal const string ProviderErrorBodyKey = "Octo.LlmProviderErrorBody";

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.GetType() == typeof(HttpRequestException) &&
                                              ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed &&
                                              !NamesAnUnknownModel(ex.StatusCode.Value,
                                                  ex.Data[ProviderErrorBodyKey] as string))
        {
            throw new HttpRequestException(BuildMessage(provider, baseUrl, ex.StatusCode.Value, ex.Message), ex,
                ex.StatusCode);
        }
    }

    /// <summary>The provider's error envelope travels with the exception for <see cref="NamesAnUnknownModel" />.</summary>
    internal static HttpRequestException WithProviderErrorBody(HttpRequestException exception, string responseBody)
    {
        exception.Data[ProviderErrorBodyKey] = responseBody;
        return exception;
    }

    /// <summary>
    ///     Whether a provider's 404 answer says that the model is not known, read from its error envelope only:
    ///     <c>error.code</c> <c>model_not_found</c> (OpenAI), an <c>error.type</c> <c>not_found_error</c> whose
    ///     message starts with <c>model:</c> (Anthropic), or an error text <c>model "x" not found</c> (Ollama, as
    ///     <c>error</c> itself or as <c>error.message</c>). Any other status, body or shape is no unknown model.
    /// </summary>
    internal static bool NamesAnUnknownModel(HttpStatusCode statusCode, string? providerErrorBody)
    {
        if (statusCode != HttpStatusCode.NotFound || string.IsNullOrWhiteSpace(providerErrorBody))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(providerErrorBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out var error))
            {
                return false;
            }

            if (error.ValueKind == JsonValueKind.String)
            {
                return OllamaUnknownModel().IsMatch(error.GetString()!);
            }

            if (error.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var code = StringProperty(error, "code");
            var type = StringProperty(error, "type");
            var message = StringProperty(error, "message") ?? string.Empty;
            return code == "model_not_found" ||
                   (type == "not_found_error" && message.StartsWith("model:", StringComparison.Ordinal)) ||
                   OllamaUnknownModel().IsMatch(message);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    /// <summary>Ollama's text for a model it does not have: <c>model "x" not found</c> (also with ' quotes).</summary>
    [GeneratedRegex("""^model ["'][^"']+["'] not found""", RegexOptions.CultureInvariant, 100)]
    private static partial Regex OllamaUnknownModel();

    /// <summary>
    ///     The message of a mismatch: the node option, the host, the path hint, the status and the provider's own
    ///     answer.
    /// </summary>
    internal static string BuildMessage(LlmProvider provider, Uri baseUrl, HttpStatusCode statusCode,
        string providerMessage)
    {
        var other = provider == LlmProvider.Anthropic ? LlmProvider.OpenAiCompatible : LlmProvider.Anthropic;
        return $"The endpoint at {baseUrl.Host} answered HTTP {(int)statusCode} to a request of the {provider} API. " +
               $"The node option 'provider' ({provider}) must match the API of the AiConfiguration's endpoint; if " +
               $"{baseUrl.Host} serves the {other} API, set provider: {other}. Also check the path of the AiConfiguration's " +
               "Endpoint URL: an OpenAI-compatible endpoint usually ends in /v1 (e.g. https://openrouter.ai/api/v1). " +
               "Nothing was retried. " +
               $"Provider answer: {providerMessage}";
    }
}
