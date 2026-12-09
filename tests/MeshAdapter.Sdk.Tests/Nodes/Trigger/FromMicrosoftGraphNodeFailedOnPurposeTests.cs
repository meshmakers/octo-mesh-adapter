using System.Net;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.MeshAdapter.Services.CallerBinding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MeshAdapter.Sdk.Tests.Nodes.Trigger;

/// <summary>
///     A batch of Teams channel messages whose run a Fail@1 node ended on purpose is processed, not a polling error:
///     FromMicrosoftGraph@1 keeps its poll interval instead of the 30 s error back-off.
/// </summary>
public class FromMicrosoftGraphNodeFailedOnPurposeTests
{
    private const string FirstDeltaUrl = "https://graph.microsoft.com/v1.0/teams/team-1/channels/channel-1/messages/delta";
    private const string NextDeltaUrl = "https://graph.microsoft.com/v1.0/next-delta";

    private const string MessageWithAttachment =
        """
        {"value":[{"id":"message-1","messageType":"message",
          "from":{"user":{"displayName":"User"}},
          "body":{"content":"invoice"},
          "attachments":[{"id":"attachment-1","name":"invoice.png","contentType":"image/png","contentUrl":"hosted"}]}],
         "@odata.deltaLink":"https://graph.microsoft.com/v1.0/next-delta"}
        """;

    [Fact]
    public async Task BatchFailedOnPurpose_KeepsPollingAtTheInterval_WithoutTheErrorBackoff()
    {
        var deltaPolls = 0;
        var handler = new RoutingHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://login.microsoftonline.com/", StringComparison.Ordinal))
            {
                return Json("""{"access_token":"graph-token"}""");
            }

            if (url == FirstDeltaUrl || url == NextDeltaUrl)
            {
                var pollNumber = Interlocked.Increment(ref deltaPolls);
                return Json(pollNumber == 1
                    ? MessageWithAttachment
                    : """{"value":[],"@odata.deltaLink":"https://graph.microsoft.com/v1.0/next-delta"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        var failedOnPurpose = await FailedOnPurposeRuns.CreateExceptionAsync();
        var context = BuildContext();
        A.CallTo(() => context.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._)).ThrowsAsync(failedOnPurpose);
        var node = new FromMicrosoftGraphNode(NullLogger<FromMicrosoftGraphNode>.Instance, HttpClients(handler),
            AnonymousCallerBinder());

        await node.StartAsync(context);
        await WaitUntilAsync(() => Volatile.Read(ref deltaPolls) >= 4);
        await node.StopAsync(context);

        A.CallTo(() => context.ExecuteAsync(A<ExecutePipelineOptions>._, A<object?>._)).MustHaveHappenedOnceExactly();
    }

    private static ITriggerContext BuildContext()
    {
        var nodeContext = A.Fake<INodeContext>();
        A.CallTo(() => nodeContext.GetNodeConfiguration<FromMicrosoftGraphNodeConfiguration>())
            .Returns(new FromMicrosoftGraphNodeConfiguration
            {
                ServerConfiguration = "graph", TeamId = "team-1", ChannelId = "channel-1", PollingIntervalSeconds = 0
            });
        var globalConfiguration = A.Fake<IGlobalConfiguration>();
        A.CallTo(() => globalConfiguration.IsDefined("graph")).Returns(true);

        var context = A.Fake<ITriggerContext>();
        A.CallTo(() => context.NodeContext).Returns(nodeContext);
        A.CallTo(() => context.GlobalConfiguration).Returns(globalConfiguration);
        return context;
    }

    private static IHttpClientFactory HttpClients(HttpMessageHandler handler)
    {
        var httpClientFactory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => httpClientFactory.CreateClient(A<string>._))
            .ReturnsLazily(() => new HttpClient(handler, disposeHandler: false));
        return httpClientFactory;
    }

    private static IChannelCallerBinder AnonymousCallerBinder()
    {
        var callerBinder = A.Fake<IChannelCallerBinder>();
        A.CallTo(callerBinder).Where(call => call.Method.Name == nameof(IChannelCallerBinder.BindAsync))
            .WithReturnType<Task<ChannelBindingResult>>()
            .Returns(ChannelBindingResult.Anonymous);
        return callerBinder;
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 250; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        Assert.Fail("Condition was not reached within the wait budget.");
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(respond(request));
        }
    }
}
