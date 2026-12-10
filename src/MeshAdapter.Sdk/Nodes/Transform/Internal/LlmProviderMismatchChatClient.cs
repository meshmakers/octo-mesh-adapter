using System.Net;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Microsoft.Extensions.AI;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     The chat client of <c>LlmQuery@1</c> at a configured endpoint (the AiConfiguration's <c>baseUrl</c> or
///     <c>providerEndpoint</c>). The wire protocol is the node option <c>provider</c>; when it does not match the
///     endpoint's API, the endpoint answers that the path is not there (HTTP 404 or 405). That failure is reported
///     with the node option and the endpoint's host, so the author fixes the option instead of the key, and with a
///     hint on the path of the Endpoint URL (an OpenAI-compatible endpoint usually ends in /v1). The path itself is
///     not printed. A 404 whose answer says the model is not known (e.g. a typo in the model name against an
///     OpenAI-compatible server) is no mismatch and passes unchanged, so the provider's own answer names the cause.
///     Nothing is retried; every other failure passes unchanged.
/// </summary>
internal sealed class LlmProviderMismatchChatClient(IChatClient inner, LlmProvider provider, Uri baseUrl)
    : DelegatingChatClient(inner)
{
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
                                              !NamesAnUnknownModel(ex.Message))
        {
            throw new HttpRequestException(BuildMessage(provider, baseUrl, ex.StatusCode.Value, ex.Message), ex,
                ex.StatusCode);
        }
    }

    /// <summary>
    ///     Whether a provider's answer says that the model is not known: <c>model_not_found</c> (OpenAI),
    ///     <c>model "x" not found</c> (Ollama) or a <c>not_found_error</c> naming the model (Anthropic).
    /// </summary>
    internal static bool NamesAnUnknownModel(string providerMessage)
    {
        return providerMessage.Contains("model", StringComparison.OrdinalIgnoreCase) &&
               (providerMessage.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                providerMessage.Contains("not_found", StringComparison.OrdinalIgnoreCase) ||
                providerMessage.Contains("does not exist", StringComparison.OrdinalIgnoreCase));
    }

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
