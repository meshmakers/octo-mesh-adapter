using System.Net;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.Tests.Helpers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Configuration;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.ServiceClient;

namespace MeshAdapter.Sdk.Tests.Nodes.Transforms;

/// <summary>
///     AB#7581: the reporting routes require a bearer token of the route tenant, so the node sends the adapter's own
///     service token (the process-wide <see cref="IServiceClientAccessToken" />) on every report request.
/// </summary>
public class GenerateAndStoreReportNodeTests : NodeTestBase
{
    private const string Tenant = "meshtest";

    private static GenerateAndStoreReportNodeConfiguration Config() => new()
    {
        TargetPath = "$.report",
        ReportDefinitionUri = "/billing.trdp",
        FileSystemFolderUri = "/",
        ReportFileNamePrefix = "bill-"
    };

    private static GenerateAndStoreReportNode CreateNode(NodeDelegate next, SequencedHttpMessageHandler handler,
        string? accessToken)
    {
        var etlContext = A.Fake<IMeshEtlContext>();
        A.CallTo(() => etlContext.TenantId).Returns(Tenant);
        var token = A.Fake<IServiceClientAccessToken>();
        A.CallTo(() => token.AccessToken).Returns(accessToken);
        var options = Microsoft.Extensions.Options.Options.Create(new MeshAdapterConfiguration
        {
            ReportingServiceUrl = "https://reporting.test"
        });
        return new GenerateAndStoreReportNode(next, options, new HttpClient(handler), etlContext, token);
    }

    [Fact]
    public async Task WithAServiceToken_SendsItAsBearer_OnTheRouteOfTheExecutionTenant()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config());
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Json("{\"reportUri\":\"bill-1.pdf\"}"));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.StartsWith($"https://reporting.test/{Tenant}/v1/reports/generateAndStore?", request.RequestUri!.ToString());
        Assert.Equal("Bearer adapter-token", Assert.Single(request.Headers.GetValues("Authorization")));
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task WithARelatedEntity_SendsTheBearerToTheRelatedEntityRoute()
    {
        var config = Config() with
        {
            RelatedRtId = Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.Parse("0123456789abcdef01234567"),
            RelatedCkTypeId = new("EnergyCommunity/BillingDocument")
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Json("{\"reportUri\":\"bill-1.pdf\"}"));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        var request = handler.Requests.Single();
        Assert.Contains("/generateAndStoreWithRelatedEntity?", request.RequestUri!.ToString());
        Assert.Equal("Bearer adapter-token", Assert.Single(request.Headers.GetValues("Authorization")));
    }

    [Fact]
    public async Task WithoutAServiceToken_SendsNoAuthorizationHeader_AndWarns()
    {
        var (dataContext, nodeContext, next, logger) = PrepareTestWithLogger(Config());
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Json("{\"reportUri\":\"bill-1.pdf\"}"));

        await CreateNode(next, handler, null).ProcessObjectAsync(dataContext, nodeContext);

        Assert.False(handler.Requests.Single().Headers.Contains("Authorization"));
        A.CallTo(() => logger.Warning(A<string>._, A<string>._,
            A<string>.That.Contains("no service access token"), A<object[]>._)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RefusedByTheReportingService_FailsWithTheCredentialHint_AndStopsThePipeline(HttpStatusCode status)
    {
        var (dataContext, nodeContext, next, logger) = PrepareTestWithLogger(Config());
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Status(status));

        await CreateNode(next, handler, null).ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => logger.Error(A<string>._, A<string>._,
            A<string>.That.Contains("AB#7581"), A<object[]>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => dataContext.Set(A<string>._, A<JsonNode?>._, A<DocumentModes>._,
            A<ValueKinds>._, A<TargetValueWriteModes>._)).MustNotHaveHappened();
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    // The report format is chosen per call. The default is never sent; any other format must be
    // confirmed by the report service, because an older service ignores the parameter and stores a PDF.

    private const string StoredId = "0123456789abcdef01234567";

    private static string Answer(string? outputFormat) => outputFormat == null
        ? $"{{\"fileSystemRtId\":\"{StoredId}\",\"reportUri\":\"bill-1.pdf\"}}"
        : $"{{\"fileSystemRtId\":\"{StoredId}\",\"reportUri\":\"bill-1.pdf\",\"outputFormat\":\"{outputFormat}\"}}";

    [Theory]
    [InlineData(null)]
    [InlineData(ReportOutputFormatDto.Pdf)]
    public async Task PdfOrUnset_SendsNoOutputFormatParameter_AndAcceptsAnAnswerWithoutConfirmation(
        ReportOutputFormatDto? format)
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = format });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer(null)));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        Assert.DoesNotContain("outputFormat", handler.Requests.Single().RequestUri!.ToString(),
            StringComparison.OrdinalIgnoreCase);
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(ReportOutputFormatDto.PdfA, "PdfA")]
    [InlineData(ReportOutputFormatDto.Xlsx, "Xlsx")]
    [InlineData(ReportOutputFormatDto.Docx, "Docx")]
    public async Task OtherFormat_IsSent_AndAConfirmingAnswerLandsAtTargetPath(ReportOutputFormatDto format, string name)
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = format });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer(name)));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        Assert.Contains($"&outputFormat={name}", handler.Requests.Single().RequestUri!.ToString());
        A.CallTo(() => dataContext.Set("$.report",
                A<JsonNode?>.That.Matches(n => n!["fileSystemRtId"]!.GetValue<string>() == StoredId),
                A<DocumentModes>._, A<ValueKinds>._, A<TargetValueWriteModes>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task OtherFormat_WithRelatedEntity_IsSentOnTheRelatedEntityRoute()
    {
        var config = Config() with
        {
            OutputFormat = ReportOutputFormatDto.Xlsx,
            RelatedRtId = Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.Parse("0123456789abcdef01234567"),
            RelatedCkTypeId = new("EnergyCommunity/BillingDocument")
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer("Xlsx")));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        var uri = handler.Requests.Single().RequestUri!.ToString();
        Assert.Contains("/generateAndStoreWithRelatedEntity?", uri);
        Assert.Contains("&outputFormat=Xlsx", uri);
    }

    [Fact]
    public async Task ConfirmationIsMatchedCaseInsensitively()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer("xlsx")));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => next(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Pdf")]
    [InlineData("Docx")]
    [InlineData("PdfA")]
    public async Task OtherFormat_WithAMissingOrDifferentConfirmation_FailsTheExecution_AndStoresNothing(string? confirmed)
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        var body = confirmed == null ? Answer(null) : Answer(confirmed);
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(body));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("'Xlsx'", ex.Message);
        Assert.Contains(confirmed == null ? "no output format" : $"'{confirmed}'", ex.Message);
        if (confirmed is null or "Pdf")
        {
            Assert.Contains("too old", ex.Message);
        }
        else
        {
            Assert.DoesNotContain("too old", ex.Message);
            Assert.Contains("not in the requested format", ex.Message);
        }
        A.CallTo(() => dataContext.Set(A<string>._, A<JsonNode?>._, A<DocumentModes>._,
            A<ValueKinds>._, A<TargetValueWriteModes>._)).MustNotHaveHappened();
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task OtherFormat_WithANullConfirmation_FailsTheExecution()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Docx });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(
            $"{{\"fileSystemRtId\":\"{StoredId}\",\"reportUri\":\"bill-1.pdf\",\"outputFormat\":null}}"));

        await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task OtherFormat_WithANonJsonAnswer_FailsTheExecution()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.PdfA });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Status(HttpStatusCode.OK, "stored"));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("no output format", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "Unknown output format Odt")]
    [InlineData(HttpStatusCode.Unauthorized, "token expired")]
    [InlineData(HttpStatusCode.Forbidden, "no access")]
    [InlineData(HttpStatusCode.InternalServerError, "logo could not be loaded")]
    public async Task OtherFormat_WithAFailedRequest_FailsTheExecutionNamingStatusAndServiceMessage(
        HttpStatusCode status, string serviceMessage)
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.PdfA });
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Json($"{{\"errorMessage\":\"{serviceMessage}\"}}", status));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains($"{(int)status} {status}", ex.Message);
        Assert.Contains(serviceMessage, ex.Message);
        Assert.Contains("'PdfA'", ex.Message);
        A.CallTo(() => dataContext.Set(A<string>._, A<JsonNode?>._, A<DocumentModes>._,
            A<ValueKinds>._, A<TargetValueWriteModes>._)).MustNotHaveHappened();
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task OtherFormat_WithATransportException_FailsTheExecution()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Throws(new HttpRequestException("connection refused")));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("connection refused", ex.Message);
        Assert.Contains("may already be stored", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("adapter-token")]
    [InlineData("1")]
    [InlineData("Odt")]
    public async Task OtherFormat_WithAConfirmationThatIsNoFormatName_NeverQuotesIt(string confirmed)
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer(confirmed)));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain($"'{confirmed}'", ex.Message);
        Assert.DoesNotContain("adapter-token", ex.Message);
        Assert.Contains("no known format name", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task OtherFormat_WhenCancelled_StaysCancellation()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Throws(new OperationCanceledException("cancelled")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));
    }

    [Fact]
    public async Task OtherFormat_WithAnHttpTimeout_FailsTheExecutionAsATimeout()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Throws(
            new TaskCanceledException("timed out", new TimeoutException())));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("timeout", ex.Message);
        Assert.Contains("'Xlsx'", ex.Message);
        Assert.Contains("may already be stored", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task OtherFormat_WithAnErrorBodyThatEchoesTheToken_NeverCarriesTheToken()
    {
        const string token = "adapter-token-0123456789abcdef";
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.PdfA });
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Status(
            HttpStatusCode.InternalServerError, $"upstream said: Authorization: Bearer {token} rejected"));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, token).ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain(token, ex.Message);
        Assert.Contains("500", ex.Message);
    }

    [Fact]
    public async Task OtherFormat_WhenTheTokenSitsAcrossTheCutOffInTheServiceMessage_NeverCarriesAnyPartOfIt()
    {
        const string token = "adapter-token-0123456789abcdef";
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.PdfA });
        // the token starts a few characters before character 500 of the message
        var message = new string('x', 490) + token + new string('y', 50);
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(
            $"{{\"errorMessage\":\"{message}\"}}", HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, token).ProcessObjectAsync(dataContext, nodeContext));

        Assert.DoesNotContain("adapter-token", ex.Message);
        Assert.DoesNotContain("0123456789abcdef", ex.Message);
    }

    [Fact]
    public async Task OtherFormat_WhenThePreparationFails_SaysNothingWasSent_NotThatTheReportMayBeStored()
    {
        var config = Config() with
        {
            OutputFormat = ReportOutputFormatDto.Xlsx,
            ReportParameters = [new HttpPathParameter { Name = "period", ValuePath = "$.period" }]
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        A.CallTo(() => dataContext.Get<string>("$.period")).Throws(new InvalidOperationException("no such path"));
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer("Xlsx")));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("nothing was sent", ex.Message);
        Assert.Contains("no such path", ex.Message);
        Assert.DoesNotContain("may already be stored", ex.Message);
        Assert.Empty(handler.Requests);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task OtherFormat_WhenStoringTheAnswerFails_SaysTheReportMayBeStored_NotThatTheRequestFailed()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config() with { OutputFormat = ReportOutputFormatDto.Xlsx });
        A.CallTo(() => dataContext.Set(A<string>._, A<JsonNode?>._, A<DocumentModes>._,
            A<ValueKinds>._, A<TargetValueWriteModes>._)).Throws(new InvalidOperationException("target is read-only"));
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer("Xlsx")));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("may already be stored", ex.Message);
        Assert.Contains("target is read-only", ex.Message);
        Assert.DoesNotContain("request for output format 'Xlsx' failed", ex.Message);
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ReportOutputFormatDto.Pdf)]
    public async Task PdfOrUnset_KeepsLoggingAndStopping_WhenTheRequestFails(ReportOutputFormatDto? format)
    {
        var (dataContext, nodeContext, next, logger) =
            PrepareTestWithLogger(Config() with { OutputFormat = format });
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Status(HttpStatusCode.InternalServerError, "boom"));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => logger.Error(A<string>._, A<string>._,
            A<string>.That.Contains("HTTP request failed"), A<object[]>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Pdf_WithATransportException_KeepsLoggingAndStopping()
    {
        var (dataContext, nodeContext, next) = PrepareTest(Config());
        var handler = new SequencedHttpMessageHandler(
            SequencedHttpMessageHandler.Throws(new HttpRequestException("connection refused")));

        await CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => next(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("outputFormat")]
    [InlineData("OUTPUTFORMAT")]
    public async Task ReportParameterNamedOutputFormat_IsRefused_BeforeAnyRequest(string name)
    {
        var config = Config() with
        {
            ReportParameters = [new HttpPathParameter { Name = name, Value = "Xlsx" }]
        };
        var (dataContext, nodeContext, next) = PrepareTest(config);
        var handler = new SequencedHttpMessageHandler(SequencedHttpMessageHandler.Json(Answer(null)));

        var ex = await Assert.ThrowsAnyAsync<PipelineExecutionException>(() =>
            CreateNode(next, handler, "adapter-token").ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("reserved", ex.Message);
        Assert.Empty(handler.Requests);
    }
}
