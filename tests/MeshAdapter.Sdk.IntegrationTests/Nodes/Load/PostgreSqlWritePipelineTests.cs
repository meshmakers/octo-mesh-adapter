using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using FakeItEasy;
using MeshAdapter.Sdk.IntegrationTests.Fixtures;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter;
using Meshmakers.Octo.Sdk.MeshAdapter.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Load;

/// <summary>PostgreSQL in a container as external target database.</summary>
public sealed class PostgreSqlTargetFixture : IAsyncLifetime
{
    public const string Password = "fake-postgres-password-42";

    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17-bookworm")
        .WithDatabase("target").WithUsername("writer").WithPassword(Password).Build();

    public async ValueTask InitializeAsync() => await Container.StartAsync();

    public async ValueTask DisposeAsync() => await Container.DisposeAsync();
}

/// <summary>
///     <c>PostgreSqlWrite@1</c> in the mesh adapter: YAML through the adapter's registrations, its orchestrator and
///     <see cref="MeshAdapterTriggerContext" />, which reports the execution, against PostgreSQL in a container.
/// </summary>
[Trait("Category", "Integration")]
[Collection("Sequential")]
public class PostgreSqlWritePipelineTests(PipelineExecutionFixture fixture, PostgreSqlTargetFixture target)
    : IClassFixture<PipelineExecutionFixture>, IClassFixture<PostgreSqlTargetFixture>
{
    private const string RowValue = "confidential-row-value";
    private const string TenantId = "pg-tenant";

    private readonly string _table = $"t_{Guid.NewGuid():N}";
    private readonly IPipelineExecutionReporter _reporter = A.Fake<IPipelineExecutionReporter>();
    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    public async Task UpsertAndDelete_ByACompositeKey()
    {
        await ExecuteSqlAsync($"""
            CREATE TABLE {_table} (tenant text, no int, name text, untouched text DEFAULT 'default', PRIMARY KEY (tenant, no));
            INSERT INTO {_table} VALUES ('north', 1, 'old', 'kept'), ('south', 1, 'other', 'kept');
            """);
        const string columns = """
                  - column: tenant
                    value: north
                  - column: no
                    valuePath: $.no
                  - column: name
                    valuePath: $.name
            """;

        await RunAsync(Yaml("Upsert", "tenant, no", columns),
            """{"rows":[{"no":1,"name":"new"},{"no":2,"name":"'); DROP TABLE x; --"}]}""");

        Assert.Equal("north:1:new:kept,north:2:'); DROP TABLE x; --:default,south:1:other:kept", await ScalarAsync(
            $"SELECT string_agg(concat_ws(':', tenant, no, name, untouched), ',' ORDER BY tenant, no) FROM {_table}"));
        var (status, error, _) = Report();
        Assert.Equal(PipelineExecutionStatus.Completed, status);
        Assert.Null(error);
        Assert.DoesNotContain(PostgreSqlTargetFixture.Password, _logs.Text);

        Fake.ClearRecordedCalls(_reporter);
        await RunAsync(Yaml("Delete", "tenant, no", columns), """{"rows":[{"no":"1"},{"no":99}]}""");

        Assert.Equal("north:2,south:1", await ScalarAsync(
            $"SELECT string_agg(concat_ws(':', tenant, no), ',' ORDER BY tenant, no) FROM {_table}"));
        Assert.Equal(PipelineExecutionStatus.Completed, Report().Status);
    }

    /// <summary>The server takes the type of the column: values from strings, from native JSON, with a cast, and null.</summary>
    [Fact]
    public async Task ColumnTypes_TakeTheValue_AndNull()
    {
        (string Type, string Json, string Expected, string? Cast)[] cases =
        [
            ("int", "\"42\"", "42", null),
            ("int", "42", "42", null),
            ("int", "12.0", "12", "Numeric"),
            ("bigint", "9007199254740993", "9007199254740993", null),
            ("numeric(20,4)", "\"1234567890.1234\"", "1234567890.1234", null),
            ("numeric(20,4)", "1234567890.1234", "1234567890.1234", null),
            ("double precision", "1.5e3", "1500", null),
            ("boolean", "true", "true", null),
            ("boolean", "\"False\"", "false", null),
            ("text", "\"O'Reilly \u00fc\"", "O'Reilly \u00fc", null),
            ("text", "12.50", "12.50", null),
            ("uuid", "\"6F9619FF-8B86-D011-B42D-00C04FC964FF\"", "6f9619ff-8b86-d011-b42d-00c04fc964ff", null),
            ("date", "\"2026-02-28\"", "2026-02-28", null),
            ("time", "\"13:45:10\"", "13:45:10", null),
            ("timestamp", "\"2026-02-28T13:45:10\"", "2026-02-28 13:45:10", null),
            ("timestamp", "\"2026-02-28T13:45:10+02:00\"", "2026-02-28 11:45:10", "TimestampTz"),
            ("timestamptz", "\"2026-02-28T13:45:10+02:00\"", "2026-02-28 11:45:10+00", null),
            ("timestamptz", "\"2026-02-28T13:45:10\"", "2026-02-28 13:45:10+00", null),
            ("jsonb", "{\"a\":[1,\"b\"]}", "{\"a\": [1, \"b\"]}", null),
            ("jsonb", "\"{\\\"a\\\":1}\"", "{\"a\": 1}", null),
            ("json", "[1,2]", "[1,2]", null),
            ("text[]", "\"{a,b}\"", "{a,b}", null)
        ];
        await ExecuteSqlAsync($"CREATE TABLE {_table} (id int PRIMARY KEY, " +
                              string.Join(", ", cases.Select((c, i) => $"c{i} {c.Type}")) + ")");
        var columns = "      - column: id\n        valuePath: $.id\n" + string.Join('\n', cases.Select((c, i) =>
            $"      - column: c{i}\n        valuePath: $.c{i}" + (c.Cast is null ? "" : $"\n        dbType: {c.Cast}")));
        var row = string.Join(", ", cases.Select((c, i) => $"\"c{i}\":{c.Json}"));

        await RunAsync(Yaml("Upsert", "id", columns),
            $$"""{"rows":[{"id":1,{{row}}},{"id":2,"c0":null},{"id":3}]}""");

        for (var i = 0; i < cases.Length; i++)
        {
            Assert.Equal($"{cases[i].Type}: {cases[i].Expected}",
                $"{cases[i].Type}: {await ScalarAsync($"SELECT c{i}::text FROM {_table} WHERE id = 1")}");
            Assert.Equal("2", await ScalarAsync($"SELECT count(*) FROM {_table} WHERE id > 1 AND c{i} IS NULL"));
        }
    }

    [Fact]
    public async Task ConstraintViolation_WritesNoRow_AndTheExecutionIsFailedWithoutValues()
    {
        await ExecuteSqlAsync(
            $"CREATE TABLE {_table} (id int PRIMARY KEY, name text CONSTRAINT no_value CHECK (name <> '{RowValue}'))");

        const string columns = """
                  - column: id
                    valuePath: $.id
                  - column: name
                    valuePath: $.name
            """;

        // Npgsql's process-wide log configuration and its trace source, as a host with observability has them. Only
        // the trace of this test counts: other tests of the process use Npgsql too.
        using var npgsqlLogs = LoggerFactory.Create(builder =>
            builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        NpgsqlLoggingConfiguration.InitializeLogging(npgsqlLogs);
        var traces = new ConcurrentQueue<string>();
        using var activity = new Activity("test").Start();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == "Npgsql";
        listener.Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
            ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStopped = stopped =>
        {
            if (stopped.TraceId == activity.TraceId)
            {
                traces.Enqueue(stopped.DisplayName);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(Yaml("Upsert", "id", columns),
            $$"""{"rows":[{"id":1,"name":"a"},{"id":2,"name":"{{RowValue}}"},{"id":3,"name":"c"}]}"""));

        Assert.Empty(traces);
        Assert.DoesNotContain(_logs.Lines, line => line.StartsWith("Npgsql", StringComparison.Ordinal));
        var logsOfTheRun = _logs.Text;

        // The listener and the log configuration work: a connection that is not the node's shows up in both.
        Assert.Equal("0", await ScalarAsync($"SELECT count(*) FROM {_table}"));
        await using (var other = new NpgsqlConnection(target.Container.GetConnectionString()))
        {
            await other.OpenAsync(TestContext.Current.CancellationToken);
        }

        NpgsqlLoggingConfiguration.InitializeLogging(NullLoggerFactory.Instance);
        Assert.NotEmpty(traces);
        Assert.Contains(_logs.Lines, line => line.StartsWith("Npgsql", StringComparison.Ordinal));

        var (status, error, output) = Report();
        Assert.Equal(PipelineExecutionStatus.Failed, status);
        Assert.Contains("SQLSTATE 23514 (CheckViolation), constraint 'no_value', row 1", error);
        foreach (var text in new[] { failure.ToString(), error, output ?? "", logsOfTheRun })
        {
            Assert.DoesNotContain(RowValue, text);
            Assert.DoesNotContain(PostgreSqlTargetFixture.Password, text);
        }

        Assert.Contains("Pipeline execution failed", logsOfTheRun);
    }

    private (PipelineExecutionStatus Status, string? Error, string? Output) Report()
    {
        var call = Assert.Single(Fake.GetCalls(_reporter),
            c => c.Method.Name == nameof(IPipelineExecutionReporter.ReportExecutionEndAsync));
        return ((PipelineExecutionStatus)call.Arguments[1]!, call.Arguments[4] as string, call.Arguments[5] as string);
    }

    private string Yaml(string operation, string keys, string columns)
    {
        return $"""
            transformations:
              - type: PostgreSqlWrite@1
                path: $.rows
                serverConfiguration: target-db
                table: {_table}
                operation: {operation}
                keyColumns: [{keys}]
                columns:
            {columns}
            """;
    }

    private async Task RunAsync(string yaml, string data)
    {
        var definition = await fixture.GetService<IPipelineConfigurationSerializer>().DeserializeAsync(yaml);
        var configuration = new JsonObject
        {
            ["host"] = target.Container.Hostname,
            ["port"] = target.Container.GetMappedPublicPort(PostgreSqlBuilder.PostgreSqlPort),
            ["database"] = "target",
            ["username"] = "writer",
            ["password"] = PostgreSqlTargetFixture.Password,
            ["tlsMode"] = 2 // Disable
        };
        var globalConfiguration = new GlobalConfigurationStub(configuration.ToJsonString());
        var pipelineId = new RtEntityId("System.Communication/Pipeline", OctoObjectId.GenerateNewId());
        var dataFlowId = OctoObjectId.GenerateNewId();
        var registration = new PipelineRegistration(TenantId, dataFlowId, pipelineId, false, definition,
            globalConfiguration, new Dictionary<string, object?>());
        var registry = A.Fake<IPipelineRegistryService>();
        PipelineRegistration? outRegistration = registration;
        A.CallTo(() => registry.TryGetPipelineRegistration(TenantId, pipelineId, out outRegistration!)).Returns(true);

        var repository = fixture.GetSystemContext().GetSystemTenantRepository();
        var contextCreator = A.Fake<IContextCreatorService>();
        A.CallTo(() => contextCreator.CreateEtlContext<IMeshEtlContext>(A<PipelineRegistration>._,
                A<ExecutePipelineOptions>._, A<Guid>._))
            .ReturnsLazily(call => Task.FromResult<IMeshEtlContext>(new MeshEtlContext(repository.TenantId, repository,
                dataFlowId, call.GetArgument<Guid>(2), pipelineId, DateTime.UtcNow, null, globalConfiguration,
                new Dictionary<string, object?>())));

        // The adapter's own orchestrator and nodes; only the services around one execution are stand-ins.
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        services.AddSingleton(registry);
        services.AddSingleton(contextCreator);
        services.AddSingleton(_reporter);
        services.AddSingleton(fixture.GetService<IEtlDataOrchestrator>());
        await using var provider = services.BuildServiceProvider();
        var trigger = new MeshAdapterTriggerContext(provider, TenantId, dataFlowId, pipelineId, A.Fake<INodeContext>(),
            globalConfiguration);

        var executionId = await trigger.StartExecutePipelineAsync(new ExecutePipelineOptions(DateTime.UtcNow),
            JsonNode.Parse(data));
        try
        {
            await trigger.EndExecutePipelineAsync(executionId);
        }
        finally
        {
            foreach (var call in Fake.GetCalls(fixture.PipelineLogger))
            {
                _logs.Lines.Enqueue(string.Join(' ', call.Arguments.Select(argument =>
                    argument is object[] values ? string.Join(' ', values) : argument?.ToString())));
            }
        }
    }

    private async Task ExecuteSqlAsync(string sql) => await ScalarAsync(sql);

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var dataSource = NpgsqlDataSource.Create(target.Container.GetConnectionString() + ";Timezone=UTC");
        await using var command = dataSource.CreateCommand(sql);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    private sealed class GlobalConfigurationStub(string json) : IGlobalConfiguration
    {
        public IEnumerable<string> GetNames() => ["target-db"];

        public bool IsDefined(string configurationName) => configurationName == "target-db";

        // As the adapter's implementation reads it.
        public T GetValue<T>(string configurationName) where T : class =>
            Meshmakers.Common.Shared.StringExtensions.Deserialize<T>(json);

        public string GetRawJson(string configurationName) => json;

        public IEnumerable<string> GetAllRawJsonByCkTypeId(string ckTypeId) => [];
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public string Text => string.Join('\n', Lines);

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Lines);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}
