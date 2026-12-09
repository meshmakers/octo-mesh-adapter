using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Sdk.MeshAdapter.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeshAdapter.Sdk.Tests.Configuration;

/// <summary>
///     AB#9824: the mesh adapter binds the runtime read guard from its configuration (section <c>RuntimeReadGuard</c>,
///     helm <c>runtimeReadGuard.mode</c> / <c>maxTake</c> as <c>OCTO_RUNTIMEREADGUARD__MODE</c> /
///     <c>__MAXTAKE</c>), defaults to Warn / 1000, and a host without <see cref="IConfiguration" /> still resolves the
///     options with the defaults instead of failing every tenant context.
/// </summary>
public class RuntimeReadGuardRegistrationTests
{
    private static ServiceProvider Build(IConfiguration? configuration)
    {
        var services = new ServiceCollection();
        if (configuration != null)
        {
            services.AddSingleton(configuration);
        }

        services.AddLogging();
        services.AddOctoMeshAdapter();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Configuration_BindsModeAndMaxTake()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RuntimeReadGuard:Mode"] = "Off",
                ["RuntimeReadGuard:MaxTake"] = "250"
            })
            .Build();
        using var provider = Build(configuration);

        var options = provider.GetRequiredService<IOptionsMonitor<RuntimeReadGuardOptions>>().CurrentValue;

        Assert.Equal("Off", options.Mode);
        Assert.Equal(250, options.MaxTake);
    }

    [Fact]
    public void WithoutConfiguration_TheDefaultsApply_AndNothingThrows()
    {
        using var provider = Build(new ConfigurationBuilder().Build());
        using var bare = Build(null);

        foreach (var p in new[] { provider, bare })
        {
            var options = p.GetRequiredService<IOptionsMonitor<RuntimeReadGuardOptions>>().CurrentValue;
            Assert.Equal("Warn", options.Mode);
            Assert.Equal(RuntimeReadGuardOptions.DefaultMaxTake, options.MaxTake);
        }
    }

    private static readonly PagedReadSignal Signal =
        new("GetRtEntitiesByType@1", "PipelineExecution/GetRtEntitiesByType@1", "tenant", "TestModel/TestType");

    private static ServiceProvider BuildWith(Dictionary<string, string?> section) =>
        Build(new ConfigurationBuilder().AddInMemoryCollection(section).Build());

    [Theory]
    [InlineData("250.5")]
    [InlineData("abc")]
    [InlineData("3000000000")]
    public void AB10713_UnbindableSection_Enforce_TheAdapterFailsClosed(string defaultTake)
    {
        // The whole host wiring: the guard reads the raw mode from the adapter's IConfiguration.
        using var provider = BuildWith(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Enforce",
            ["RuntimeReadGuard:MaxTake"] = "400",
            ["RuntimeReadGuard:DefaultTake"] = defaultTake
        });
        var paging = provider.GetRequiredService<RtReadPaging>();

        Assert.Equal(RuntimeReadGuardOptions.DefaultMaxTake, paging.PageSize);
        var refused = Assert.Throws<RuntimeReadUnboundedException>(() => paging.ApplyCap(null, Signal));
        Assert.Equal(400, refused.Limit);
        Assert.Throws<RuntimeReadUnboundedException>(() => paging.ApplyCap(401, Signal));
        Assert.Equal(400, paging.ApplyCap(400, Signal));
    }

    [Fact]
    public void AB10713_UnbindableSection_Warn_ReadsRunUnchanged()
    {
        using var provider = BuildWith(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Warn",
            ["RuntimeReadGuard:DefaultTake"] = "250.5"
        });
        var paging = provider.GetRequiredService<RtReadPaging>();

        Assert.Equal(RuntimeReadGuardOptions.DefaultMaxTake, paging.PageSize);
        Assert.Null(paging.ApplyCap(null, Signal));
        Assert.Equal(5000, paging.ApplyCap(5000, Signal));
    }

    [Fact]
    public async Task AB10713_TheAdapterStart_ReportsADefaultTakeAboveTheMaximum_BeforeAnyRead()
    {
        using var logs = new MeshAdapter.Sdk.Tests.Helpers.RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RuntimeReadGuard:Mode"] = "Enforce",
                ["RuntimeReadGuard:MaxTake"] = "1000",
                ["RuntimeReadGuard:DefaultTake"] = "2000"
            })
            .Build());
        services.AddLogging(logging => logging.AddProvider(logs));
        services.AddOctoMeshAdapter();
        await using var provider = services.BuildServiceProvider();
        var validation = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<Meshmakers.Octo.Sdk.MeshAdapter.Services.RuntimeReadGuardStartupValidation>()
            .Single();

        await validation.StartAsync(CancellationToken.None);

        var report = Assert.Single(logs.Entries, e => e.Message.Contains("is above the effective maximum"));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, report.Level);
        Assert.Contains("2000", report.Message);
        Assert.Contains("1000", report.Message);
    }

    [Fact]
    public void AB10713_Enforce_DefaultTakeAboveMaxTake_IsBoundedByMaxTake()
    {
        using var provider = BuildWith(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Enforce",
            ["RuntimeReadGuard:MaxTake"] = "1000",
            ["RuntimeReadGuard:DefaultTake"] = "2000"
        });
        var paging = provider.GetRequiredService<RtReadPaging>();

        Assert.Equal(1000, paging.ApplyCap(null, Signal));
        Assert.Throws<RuntimeReadUnboundedException>(() => paging.ApplyCap(2000, Signal));
    }
}
