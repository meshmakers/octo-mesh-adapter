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
///     not printed.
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
                                              ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            throw new HttpRequestException(BuildMessage(provider, baseUrl, ex.StatusCode.Value, ex.Message), ex,
                ex.StatusCode);
        }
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
