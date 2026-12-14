using System.ClientModel;
using System.ClientModel.Primitives;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using AIChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatFinishReason = Microsoft.Extensions.AI.ChatFinishReason;
using ChatResponseFormat = OpenAI.Chat.ChatResponseFormat;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform.Internal;

/// <summary>
///     The OpenAI Chat Completions API as a chat client of Microsoft.Extensions.AI, built on the official OpenAI
///     .NET library and its Microsoft.Extensions.AI adapter. Serves every endpoint that speaks that API at
///     <c>{baseUrl}/chat/completions</c>: OpenAI (<c>https://api.openai.com/v1</c>), Azure OpenAI
///     (<c>https://&lt;resource&gt;.openai.azure.com/openai/v1</c>, the model is the deployment name), Ollama
///     (<c>/v1</c>) and vLLM. One request per call: the <see cref="LlmQueryEngine" /> owns the tool loop and the
///     retries.
/// </summary>
/// <remarks>
///     The glue around the library, each point pinned by a test:
///     <list type="bullet">
///         <item>Transport: the adapter's provider HTTP client (no redirects, no cookies), no retries of the
///         library, a network timeout of 10 minutes (the library's default is 100 s), library logging off and a
///         fixed User-Agent, so no runtime or operating system details leave the adapter.</item>
///         <item>The key goes in <c>Authorization: Bearer</c>; a keyless endpoint gets no Authorization
///         header.</item>
///         <item>The text parts of a message are sent as one text; cache breakpoints have no meaning here. Images
///         go as <c>image_url</c> parts, a PDF (only when the node allows it) as a <c>file</c> part with the
///         <see cref="DataContent.Name" /> of the attachment as file name.</item>
///         <item>Tools and a JSON schema answer format are handed to the library as written
///         (<see cref="ChatOptions.RawRepresentationFactory" />), so the schemas go out unchanged and no
///         <c>tool_choice</c> is sent. <c>strict</c> is true only when strict mode accepts the answer schema
///         (<see cref="IsStrictCompatible" />); either way the engine validates the answer.</item>
///         <item>An answer with tool calls ends with <see cref="ChatFinishReason.ToolCalls" />, whatever its
///         <c>finish_reason</c> says (Ollama says <c>stop</c>), except an answer cut at the token limit, which
///         stays <see cref="ChatFinishReason.Length" />. The assistant message keeps the library's own
///         message as its <see cref="AIChatMessage.RawRepresentation" />, so the replay of a tool round sends the
///         arguments as the model wrote them.</item>
///         <item>A failure is thrown as <see cref="HttpRequestException" /> with a cause-first text and the raw
///         answer, or as <see cref="LlmSamplingRejectedException" /> when an HTTP 400 refuses a temperature that
///         was sent. Any other HTTP 400 to the request that first sends a PDF (not a later tool round,
///         <see cref="SendsPdfFirst" />) says the endpoint probably does not accept PDF files, without the
///         answer's body (<see cref="IsPdfRefusal" />). A request over the network timeout is an <see cref="HttpRequestException" /> with
///         <see cref="BuildTimeoutMessage" />, not the library's cancellation; a cancellation of the caller stays
///         one. The library's exception is not kept as inner exception.</item>
///         <item>The exact temperature of the engine (<see cref="LlmQueryEngine.ExactTemperatureProperty" />) is
///         not used: the library carries the temperature as a <see cref="float" />, sent as its shortest decimal
///         text (0.1 stays 0.1).</item>
///     </list>
/// </remarks>
internal sealed class OpenAiCompatibleChatClient(
    IHttpClientFactory httpClientFactory,
    string apiKey,
    Uri baseUrl) : IChatClient
{
    /// <summary>The User-Agent of every request, instead of the library's runtime and system details.</summary>
    internal const string UserAgent = "OctoMesh-MeshAdapter";

    /// <summary>How long one request may take; long tool rounds and large answers need minutes.</summary>
    internal static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(10);

    private HttpClient? _httpClient;

    /// <summary>The time one request may take; a test lowers it.</summary>
    internal TimeSpan RequestTimeout { get; init; } = NetworkTimeout;

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<AIChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var messageList = messages as IReadOnlyList<AIChatMessage> ?? messages.ToList();
        var model = options?.ModelId ??
                    throw new ArgumentException("The Chat Completions API needs a model.", nameof(options));
        if (options.MaxOutputTokens == null)
        {
            throw new ArgumentException("The Chat Completions API needs an output-token limit.", nameof(options));
        }

        var httpClient = _httpClient ??= httpClientFactory.CreateClient(AnthropicMessagesChatClient.HttpClientName);
        var chatOptions = ToLibraryOptions(options);
        var requestBody = new RequestBodySize();

        ChatResponse response;
        try
        {
            using var client = CreateChatClient(model, httpClient, requestBody).AsIChatClient();
            response = await client.GetResponseAsync(ToLibraryMessages(messageList), chatOptions, cancellationToken);
        }
        catch (ClientResultException ex)
        {
            throw ToProviderError(ex, options.Temperature != null, SendsPdfFirst(messageList), baseUrl,
                requestBody.Bytes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The library ends a request over its network timeout with a cancellation whose text points to
            // its constructor options; the caller did not cancel, so it is a provider failure like any other.
            throw new HttpRequestException(BuildTimeoutMessage(RequestTimeout));
        }

        // An answer cut at the token limit stays cut, also in the middle of a tool call: its arguments are a
        // fragment, and the engine fails it with the truncation message instead of calling the tool.
        var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        if (calls.Count > 0 && response.FinishReason != ChatFinishReason.Length)
        {
            // Arguments that are no JSON object never reach a tool: the server would run it with its defaults.
            // The JSON literal null parses without an exception and leaves no arguments, so it counts too.
            if (calls.FirstOrDefault(call => call.Exception != null || call.Arguments == null) is { } malformed)
            {
                throw new LlmAnswerRejectedException(
                    $"The model asked for the tool '{malformed.Name}' with arguments that are not a JSON object; " +
                    "no tool was called.", response.Usage);
            }

            response.FinishReason = ChatFinishReason.ToolCalls;
        }

        if (response.RawRepresentation is ChatCompletion completion)
        {
            foreach (var message in response.Messages)
            {
                message.RawRepresentation = new AssistantChatMessage(completion);
            }
        }

        return response;
    }

    /// <summary>Not supported: the engine reads whole answers.</summary>
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<AIChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException("The OpenAI-compatible chat client does not stream.");
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _httpClient?.Dispose();
    }

    /// <summary>The library's chat client for one call, on the adapter's transport (see the remarks).</summary>
    private ChatClient CreateChatClient(string model, HttpClient httpClient, RequestBodySize requestBody)
    {
        var keyless = string.IsNullOrEmpty(apiKey);

        // The library needs a credential; for a keyless endpoint the header policy removes the header it sets.
        return new ChatClient(model, new ApiKeyCredential(keyless ? "keyless" : apiKey),
            CreateClientOptions(httpClient, keyless, requestBody));
    }

    /// <summary>The library's options: the adapter's transport, no retries, the timeout, no logging.</summary>
    internal OpenAIClientOptions CreateClientOptions(HttpClient httpClient, bool keyless,
        RequestBodySize? requestBody = null)
    {
        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = baseUrl,
            Transport = new HttpClientPipelineTransport(httpClient),
            RetryPolicy = new ClientRetryPolicy(0),
            NetworkTimeout = RequestTimeout,
            ClientLoggingOptions = new ClientLoggingOptions { EnableLogging = false }
        };
        clientOptions.AddPolicy(new OutgoingHeadersPolicy(keyless, requestBody), PipelinePosition.BeforeTransport);
        return clientOptions;
    }

    /// <summary>
    ///     A message of several text parts (the engine splits the prompt for Anthropic's prompt cache) as one text,
    ///     so every server gets the plain string form of <c>content</c>; the parts concatenate to the same prompt.
    ///     Every other message goes to the library as it is.
    /// </summary>
    internal static IEnumerable<AIChatMessage> ToLibraryMessages(IEnumerable<AIChatMessage> messages)
    {
        return messages.Select(message =>
        {
            if (message.RawRepresentation != null || message.Contents.Count <= 1)
            {
                return message;
            }

            if (message.Contents.All(content => content is TextContent))
            {
                return new AIChatMessage(message.Role,
                    string.Concat(message.Contents.Cast<TextContent>().Select(t => t.Text)));
            }

            // Images and PDFs: the parts as they are, in their order (the library sends an image as an image_url
            // part with a data URL, a PDF as a file part with its name and base64 data), then the text parts
            // joined to one text part.
            if (message.Contents.All(content => content is TextContent or DataContent))
            {
                var parts = new List<AIContent>(message.Contents.OfType<DataContent>());
                parts.Add(new TextContent(string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text))));
                return new AIChatMessage(message.Role, parts);
            }

            return message;
        });
    }

    /// <summary>
    ///     The options as the library gets them: tools and answer schema leave the chat types and go in as
    ///     written (see the remarks); the engine's own properties stay here.
    /// </summary>
    internal static ChatOptions ToLibraryOptions(ChatOptions options)
    {
        var tools = options.Tools?.OfType<AIFunctionDeclaration>().ToList() ?? [];
        var schema = options.ResponseFormat is ChatResponseFormatJson { Schema: { } jsonSchema }
            ? jsonSchema.GetRawText()
            : null;

        var libraryOptions = options.Clone();
        libraryOptions.Tools = null;
        libraryOptions.ResponseFormat = null;
        libraryOptions.AdditionalProperties = null;
        libraryOptions.RawRepresentationFactory = _ =>
        {
            var completionOptions = new ChatCompletionOptions();
            foreach (var tool in tools)
            {
                completionOptions.Tools.Add(ChatTool.CreateFunctionTool(tool.Name, tool.Description,
                    BinaryData.FromString(tool.JsonSchema.GetRawText())));
            }

            if (schema != null)
            {
                completionOptions.ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat("response",
                    BinaryData.FromString(schema), jsonSchemaIsStrict: IsStrictCompatible(JsonNode.Parse(schema)));
            }

            return completionOptions;
        };
        return libraryOptions;
    }

    /// <summary>
    ///     True when strict mode can hold the answer schema, by the "Supported schemas" rules of OpenAI's
    ///     structured outputs guide: the root is an object schema (<c>type: object</c>, not <c>anyOf</c>), every
    ///     object schema sets <c>additionalProperties: false</c> and lists each of its <c>properties</c> in
    ///     <c>required</c>, and no keyword of <see cref="StrictUnsupportedKeywords" /> appears.
    ///     Otherwise the API would refuse the request in strict mode, so it goes out with strict false and the
    ///     engine validates the answer.
    /// </summary>
    internal static bool IsStrictCompatible(JsonNode? root)
    {
        return root is JsonObject obj && obj["type"] is JsonValue type &&
               type.TryGetValue<string>(out var name) && name == "object" && !obj.ContainsKey("anyOf") &&
               IsStrictCompatibleSchema(obj);
    }

    /// <summary>One (sub)schema: its own keywords, then the schemas inside it.</summary>
    private static bool IsStrictCompatibleSchema(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                return RequiresEveryProperty(obj) &&
                       !obj.Any(property => StrictUnsupportedKeywords.Contains(property.Key)) &&
                       obj.All(property => IsStrictCompatibleMember(property.Key, property.Value));
            case JsonArray array:
                return array.All(IsStrictCompatibleSchema);
            default:
                return true;
        }
    }

    /// <summary>
    ///     A member of a schema. The maps <c>properties</c> and <c>$defs</c> hold schemas under names the
    ///     author chose, so a property called <c>contains</c> is no keyword; values such as <c>enum</c> and
    ///     <c>const</c> are data, not schemas.
    /// </summary>
    private static bool IsStrictCompatibleMember(string keyword, JsonNode? value)
    {
        return keyword switch
        {
            "properties" or "$defs" or "definitions" when value is JsonObject map =>
                map.All(entry => IsStrictCompatibleSchema(entry.Value)),
            "enum" or "const" or "default" or "examples" => true,
            _ => IsStrictCompatibleSchema(value)
        };
    }

    /// <summary>
    ///     Keywords strict mode does not accept; a schema with one of them goes out with strict false. Taken from
    ///     "Supported schemas" in OpenAI's structured outputs guide
    ///     (https://developers.openai.com/api/docs/guides/structured-outputs): the composition keywords it names
    ///     as unsupported, and the type-specific keywords that are not among the supported ones (strings:
    ///     <c>pattern</c>, <c>format</c>; numbers: <c>multipleOf</c>, <c>minimum</c>, <c>maximum</c> and their
    ///     exclusive forms; arrays: <c>items</c>, <c>minItems</c>, <c>maxItems</c>; objects: none). <c>oneOf</c>
    ///     is not named there; only <c>anyOf</c> is supported, so it counts as unsupported, and so do the tuple
    ///     keywords <c>prefixItems</c>/<c>additionalItems</c> and draft-07 <c>dependencies</c>, the older form of
    ///     <c>dependentRequired</c>/<c>dependentSchemas</c>.
    /// </summary>
    internal static readonly IReadOnlySet<string> StrictUnsupportedKeywords = new HashSet<string>(StringComparer.Ordinal)
    {
        // Composition and conditionals.
        "allOf", "oneOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas", "dependencies",
        // Strings.
        "minLength", "maxLength",
        // Objects.
        "patternProperties", "unevaluatedProperties", "propertyNames", "minProperties", "maxProperties",
        // Arrays.
        "unevaluatedItems", "contains", "minContains", "maxContains", "uniqueItems", "prefixItems", "additionalItems"
    };

    /// <summary>
    ///     True when the schema is no object schema, or forbids other properties (<c>additionalProperties:
    ///     false</c>) and lists each of its <c>properties</c> in <c>required</c>, as strict mode demands of every
    ///     object. An object schema is one with <c>type: object</c> (also in a type list) or with
    ///     <c>properties</c>.
    /// </summary>
    private static bool RequiresEveryProperty(JsonObject schema)
    {
        if (!IsObjectSchema(schema))
        {
            return true;
        }

        if (schema["additionalProperties"] is not JsonValue additional ||
            !additional.TryGetValue<bool>(out var allowed) || allowed)
        {
            return false;
        }

        if (schema["properties"] is not JsonObject properties)
        {
            return true;
        }

        var required = schema["required"] is JsonArray list
            ? list.Select(item => item is JsonValue value && value.TryGetValue<string>(out var name) ? name : null)
                .ToHashSet(StringComparer.Ordinal)
            : [];
        return properties.All(property => required.Contains(property.Key));
    }

    private static bool IsObjectSchema(JsonObject schema)
    {
        return schema.ContainsKey("properties") || schema["type"] switch
        {
            JsonValue value => value.TryGetValue<string>(out var name) && name == "object",
            JsonArray list => list.Any(item => item is JsonValue value && value.TryGetValue<string>(out var name) &&
                                               name == "object"),
            _ => false
        };
    }

    /// <summary>The message of a request that got no answer within <paramref name="timeout" />.</summary>
    internal static string BuildTimeoutMessage(TimeSpan timeout)
    {
        return string.Create(CultureInfo.InvariantCulture,
            $"The provider did not answer within the network timeout of {timeout.TotalSeconds:0.###} s. ") +
               "No answer was produced; retry later or reduce the request size.";
    }

    /// <summary>The library's failure as the engine expects it (see the remarks).</summary>
    private static HttpRequestException ToProviderError(ClientResultException ex, bool temperatureSent,
        bool pdfSentFirst, Uri endpoint, long? requestBodyBytes)
    {
        if (ex.Status == 0)
        {
            // No answer at all (e.g. connection refused): the library's text names the cause.
            return new HttpRequestException(ex.Message);
        }

        var rawResponse = ex.GetRawResponse();
        var body = rawResponse?.Content?.ToString() ?? string.Empty;
        var status = (HttpStatusCode)ex.Status;

        // An HTTP 400 to the request that first sends a PDF is named as a refusal of the PDF first, whatever the
        // shape of the answer: endpoints refuse the file part in shapes the envelope check below does not know.
        // A 400 in a later tool round goes through the rules below, with the answer's body.
        if (pdfSentFirst && IsPdfRefusal(status, body, temperatureSent))
        {
            return new HttpRequestException(BuildPdfRefusedMessage(endpoint), null, status);
        }

        // An answer without a provider error envelope (e.g. an nginx 413 HTML page) comes from a gateway
        // or ingress in between and is named as such. Redirects keep their own message.
        if (ex.Status is < 300 or >= 400 && !LlmIntermediaryError.IsProviderErrorEnvelope(body))
        {
            string? contentType = null;
            rawResponse?.Headers.TryGetValue("Content-Type", out contentType);
            return new HttpRequestException(LlmIntermediaryError.BuildMessage("the provider",
                LlmIntermediaryError.HostOf(endpoint.AbsoluteUri), status, rawResponse?.ReasonPhrase,
                requestBodyBytes, contentType, body), null, status);
        }

        var message = BuildApiErrorMessage(status, body);
        return temperatureSent && TryReadSamplingRejection(status, body, out var providerError)
            ? new LlmSamplingRejectedException(message, providerError)
            : LlmProviderMismatchChatClient.WithProviderErrorBody(new HttpRequestException(message, null, status),
                body);
    }

    /// <summary>
    ///     A cause-first message for a non-success answer, for the audit record of the pipeline execution:
    ///     rate limit or quota (429), redirect (3xx) and input over the context window (400) are spelled out,
    ///     any other status falls back to the status code. The raw body is always appended; the engine masks
    ///     the registered secrets of the execution before the message is logged or stored.
    /// </summary>
    internal static string BuildApiErrorMessage(HttpStatusCode statusCode, string responseBody)
    {
        var code = (int)statusCode;
        var hint = code switch
        {
            429 => "The provider rejected the request with a rate limit / token quota error (HTTP 429). " +
                   "No answer was produced and nothing could be processed — retry later, lower the " +
                   "request frequency, or reduce the request size.",
            >= 300 and < 400 =>
                $"The provider answered with a redirect (HTTP {code}). Redirects are not followed, so neither " +
                "the request nor its data go to another origin; configure the endpoint that answers.",
            400 when IsContextLengthError(responseBody) =>
                "The provider rejected the request because the input exceeds the model's context window " +
                "(HTTP 400). Reduce the input size (e.g. a smaller batch or less context) and retry.",
            _ => $"Provider API error (HTTP {code} {statusCode})."
        };

        return $"{hint} Response body: {responseBody}";
    }

    /// <summary>
    ///     Whether the request is the first to send its PDF: a message carries a PDF (a file part on the wire) and
    ///     no answer of the model (an assistant or tool message) follows it. A tool round sends the PDF again after
    ///     the model's tool calls; the endpoint has read it once, so a 400 there has another cause.
    /// </summary>
    internal static bool SendsPdfFirst(IReadOnlyList<AIChatMessage> messages)
    {
        var last = -1;
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Contents.Any(content =>
                    content is DataContent { MediaType: LlmAttachmentLoader.PdfMediaType }))
            {
                last = i;
            }
        }

        return last >= 0 && !messages.Skip(last + 1)
            .Any(message => message.Role == ChatRole.Assistant || message.Role == ChatRole.Tool);
    }

    /// <summary>
    ///     An HTTP 400 to a request with a PDF is taken as a refusal of the PDF, unless it is an input over the
    ///     context window or a refused temperature, which keep their own messages. Endpoints word the refusal too
    ///     differently to match on it: some name the file or a content type, others only answer that a content
    ///     part's <c>type</c> is not one of the values their request schema allows.
    /// </summary>
    internal static bool IsPdfRefusal(HttpStatusCode statusCode, string responseBody, bool temperatureSent)
    {
        return statusCode == HttpStatusCode.BadRequest && !IsContextLengthError(responseBody) &&
               !(temperatureSent && TryReadSamplingRejection(statusCode, responseBody, out _));
    }

    /// <summary>
    ///     The message of an endpoint that refused a request with a PDF: cause and remedy, never the answer's body
    ///     (it may quote the request). It says "probably" because a 400 to a request with a PDF may have another
    ///     cause.
    /// </summary>
    internal static string BuildPdfRefusedMessage(Uri endpoint)
    {
        return $"The endpoint at {endpoint.Host} refused the request with a PDF attachment (HTTP 400); it probably " +
               "does not accept PDF files. Remove the PDF or use an endpoint and model that read PDF files. " +
               "The endpoint's answer is not shown.";
    }

    private static bool IsContextLengthError(string responseBody)
    {
        return AnthropicMessagesChatClient.IsContextLengthError(responseBody) ||
               responseBody.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     An HTTP 400 that refuses the temperature: its error names <c>temperature</c> as the <c>param</c> or in
    ///     the message. The error is the <c>error</c> object of the answer (OpenAI, Ollama) or the answer itself
    ///     (vLLM), also as the only element of an array (Google). <paramref name="providerError" /> is <c>{type}: {message}</c>, or the message alone.
    /// </summary>
    internal static bool TryReadSamplingRejection(HttpStatusCode statusCode, string? responseBody,
        out string? providerError)
    {
        providerError = null;
        if (statusCode != HttpStatusCode.BadRequest || string.IsNullOrEmpty(responseBody))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!LlmIntermediaryError.TryGetErrorRoot(document.RootElement, out var root))
            {
                return false;
            }

            var error = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            // An explicit param decides; the message counts only when the provider names no param.
            var message = ReadString(error, "message");
            var param = ReadString(error, "param");
            var namesTemperature = param != null
                ? param == "temperature"
                : message?.Contains("temperature", StringComparison.OrdinalIgnoreCase) ?? false;
            if (!namesTemperature)
            {
                return false;
            }

            var type = ReadString(error, "type");
            providerError = string.IsNullOrEmpty(type) ? message : $"{type}: {message}";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    /// <summary>The size of the request body of one call, recorded on its way out (for an intermediary's 413).</summary>
    internal sealed class RequestBodySize
    {
        public long? Bytes { get; set; }
    }

    /// <summary>
    ///     The headers every request leaves with: <see cref="UserAgent" /> instead of the library's runtime and
    ///     operating system details, and for a keyless endpoint no Authorization header; it also records the size of
    ///     the request body.
    /// </summary>
    private sealed class OutgoingHeadersPolicy(bool keyless, RequestBodySize? requestBody) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline,
            int currentIndex)
        {
            Apply(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline,
            int currentIndex)
        {
            Apply(message);
            return ProcessNextAsync(message, pipeline, currentIndex);
        }

        private void Apply(PipelineMessage message)
        {
            message.Request.Headers.Set("User-Agent", UserAgent);
            if (requestBody != null && message.Request.Content is { } content &&
                content.TryComputeLength(out var length))
            {
                requestBody.Bytes = length;
            }

            if (keyless)
            {
                message.Request.Headers.Remove("Authorization");
            }
        }
    }
}
