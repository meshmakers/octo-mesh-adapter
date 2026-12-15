using System.Text;
using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.Adapters;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.HttpRequests;
using MeshAdapter.Sdk.Tests.Services.HttpRequests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HttpMethod = Meshmakers.Octo.MeshAdapter.Nodes.Trigger.HttpMethod;

namespace MeshAdapter.Sdk.Tests.Nodes.Trigger;

/// <summary>
/// How the HTTP triggers hand a request body to the pipeline by its Content-Type. Version 2 compares
/// the media type without its parameters (RFC 9110, section 8.3.1) and parses <c>+json</c> types too;
/// version 1 keeps its released behaviour: only an exact <c>application/json</c> is parsed.
/// </summary>
public class FromHttpRequestJsonMediaTypeTests
{
    private const string TenantId = "testTenant";
    private const string JsonBody = "{\"name\":\"test\",\"value\":42}";

    private readonly RecordingAdapterEventService _eventService = new();
    private readonly HttpRequestService _httpRequestService;
    private readonly INodeContext _nodeContext = A.Fake<INodeContext>();
    private readonly ITriggerContext _triggerContext = A.Fake<ITriggerContext>();
    private JsonNode? _input;

    public FromHttpRequestJsonMediaTypeTests()
    {
        _httpRequestService = new HttpRequestService(
            Options.Create(new AdapterOptions { DedicatedTenantId = TenantId }),
            Options.Create(new MeshAdapterConfiguration { AuditAnonymousInvocations = false }),
            _eventService, NullLogger<HttpRequestService>.Instance);

        A.CallTo(() => _triggerContext.TenantId).Returns(TenantId);
        A.CallTo(() => _triggerContext.NodeContext).Returns(_nodeContext);
        A.CallTo(() => _triggerContext.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .Invokes(call => _input = call.Arguments[1] as JsonNode)
            .Returns(Task.FromResult<object?>(null));
    }

    private async Task<JsonNode> SendToVersion2(string body, string contentType)
    {
        A.CallTo(() => _nodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration2>())
            .Returns(new FromHttpRequestNodeConfiguration2
            {
                Path = "/webhook", Method = HttpMethod.Post, AllowAnonymous = true
            });
        var node = new FromHttpRequestNode2(NullLogger<FromHttpRequestNode2>.Instance, _httpRequestService,
            _eventService, A.Fake<IHttpTriggerDryRunEndpoints>());

        await node.StartAsync(_triggerContext);
        return await Send(body, contentType);
    }

    private async Task<JsonNode> SendToVersion1(string body, string contentType)
    {
        A.CallTo(() => _nodeContext.GetNodeConfiguration<FromHttpRequestNodeConfiguration>())
            .Returns(new FromHttpRequestNodeConfiguration { Path = "/webhook", Method = HttpMethod.Post });
        var node = new FromHttpRequestNode(NullLogger<FromHttpRequestNode>.Instance, _httpRequestService);

        await node.StartAsync(_triggerContext);
        return await Send(body, contentType);
    }

    private async Task<JsonNode> Send(string body, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = $"/{TenantId}/webhook";
        context.Request.ContentType = contentType;
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();

        Assert.True(await _httpRequestService.SendRequestAsync(context));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.NotNull(_input);
        return _input!;
    }

    [Theory]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/json;charset=UTF-8")]
    [InlineData("Application/JSON")]
    [InlineData("application/problem+json")]
    [InlineData("application/vnd.api+json; charset=utf-8")]
    public async Task Version2_JsonMediaType_BodyIsParsed(string contentType)
    {
        var input = await SendToVersion2(JsonBody, contentType);

        var body = Assert.IsType<JsonObject>(input["body"]);
        Assert.Equal("test", body["name"]?.GetValue<string>());
        Assert.Equal(42, body["value"]?.GetValue<int>());
        Assert.False(input.AsObject().ContainsKey("contentType"));
        Assert.False(input.AsObject().ContainsKey("contentLength"));
    }

    [Fact]
    public async Task Version2_ExactApplicationJson_BodyIsParsed()
    {
        var input = await SendToVersion2(JsonBody, "application/json");

        Assert.Equal(42, input["body"]?["value"]?.GetValue<int>());
    }

    [Fact]
    public async Task Version2_JsonMediaTypeWithInvalidBody_KeepsTheTextShape()
    {
        const string notJson = "{not json";

        var input = await SendToVersion2(notJson, "application/json; charset=utf-8");

        Assert.Equal(notJson, input["body"]?.GetValue<string>());
        Assert.Equal("application/json; charset=utf-8", input["contentType"]?.GetValue<string>());
        Assert.Equal(Encoding.UTF8.GetByteCount(notJson), input["contentLength"]?.GetValue<long>());
    }

    [Fact]
    public async Task Version2_JsonNullLiteral_IsAJsonNullNotText()
    {
        var input = await SendToVersion2("null", "application/json; charset=utf-8");

        Assert.True(input.AsObject().ContainsKey("body"));
        Assert.Null(input["body"]);
    }

    [Fact]
    public async Task Version2_TextPlain_StaysAString()
    {
        var input = await SendToVersion2(JsonBody, "text/plain");

        Assert.Equal(JsonBody, input["body"]?.GetValue<string>());
        Assert.False(input.AsObject().ContainsKey("contentType"));
    }

    [Fact]
    public async Task Version2_TextPlainWithCharset_StaysTextWithContentType()
    {
        var input = await SendToVersion2(JsonBody, "text/plain; charset=utf-8");

        Assert.Equal(JsonBody, input["body"]?.GetValue<string>());
        Assert.Equal("text/plain; charset=utf-8", input["contentType"]?.GetValue<string>());
        Assert.Equal(Encoding.UTF8.GetByteCount(JsonBody), input["contentLength"]?.GetValue<long>());
    }

    [Fact]
    public async Task Version2_JsonLookingMediaTypeThatIsNotJson_StaysText()
    {
        // A parameter that names JSON does not make the media type JSON.
        var input = await SendToVersion2(JsonBody, "text/plain; profile=application/json");

        Assert.Equal(JsonBody, input["body"]?.GetValue<string>());
        Assert.Equal("text/plain; profile=application/json", input["contentType"]?.GetValue<string>());
    }

    [Fact]
    public async Task Version2_OctetStream_StaysBase64()
    {
        var input = await SendToVersion2(JsonBody, "application/octet-stream");

        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonBody)), input["body"]?.GetValue<string>());
        Assert.Equal("base64", input["bodyEncoding"]?.GetValue<string>());
        Assert.Equal("application/octet-stream", input["contentType"]?.GetValue<string>());
    }

    /// <remarks>A released node version keeps its behaviour: version 1 still hands such a body on as text.</remarks>
    [Theory]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/problem+json")]
    public async Task Version1_JsonMediaTypeWithParameterOrSuffix_StaysText(string contentType)
    {
        var input = await SendToVersion1(JsonBody, contentType);

        Assert.Equal(JsonBody, input["body"]?.GetValue<string>());
        Assert.Equal(contentType, input["contentType"]?.GetValue<string>());
    }

    [Fact]
    public async Task Version1_ExactApplicationJson_BodyIsParsed()
    {
        var input = await SendToVersion1(JsonBody, "application/json");

        Assert.Equal(42, input["body"]?["value"]?.GetValue<int>());
    }

    [Theory]
    [InlineData("application/json", true)]
    [InlineData("application/json; charset=utf-8", true)]
    [InlineData("APPLICATION/JSON ; charset=\"utf-8\"", true)]
    [InlineData("application/ld+json", true)]
    [InlineData("application/merge-patch+json", true)]
    [InlineData("text/json", false)]
    [InlineData("text/plain", false)]
    [InlineData("application/jsonx", false)]
    [InlineData("application/x-json-stream", false)]
    [InlineData("application/vnd.foo+jsonx", false)]
    [InlineData("multipart/form-data; boundary=x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not a media type", false)]
    public void IsJsonMediaType_ComparesTheMediaTypeWithoutParameters(string? contentType, bool expected)
    {
        Assert.Equal(expected, HttpRequestService.IsJsonMediaType(contentType));
    }
}
