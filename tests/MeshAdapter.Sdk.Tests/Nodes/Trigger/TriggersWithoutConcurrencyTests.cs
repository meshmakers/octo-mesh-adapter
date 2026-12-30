using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MeshAdapter.Sdk.Tests.Nodes.Trigger;

/// <summary>
///     AB#11359: triggers that cannot deal with a refused start refuse the <c>concurrency</c> setting at deployment instead
///     of losing a mail or starting a refused run later.
/// </summary>
public class TriggersWithoutConcurrencyTests
{
    public static TheoryData<TriggerNodeConfiguration, string> Triggers => new()
    {
        { new FromEmailNodeConfiguration { ServerConfiguration = "mail" }, "FromEmail@1" },
        { new FromMicrosoftGraphEmailNodeConfiguration { ServerConfiguration = "graph", Mailbox = "a@example.com" }, "FromMicrosoftGraphEmail@1" },
        { new FromSendNotificationNodeConfiguration(), "FromSendNotification@1" },
        { new FromSignalNodeConfiguration(), "FromSignal@1" },
        { new FromMicrosoftGraphNodeConfiguration { ServerConfiguration = "graph", TeamId = "team", ChannelId = "channel" }, "FromMicrosoftGraph@1" },
        { new FromTeamsBotNodeConfiguration { ServerConfiguration = "bot" }, "FromTeamsBot@1" }
    };

    [Theory]
    [MemberData(nameof(Triggers))]
    public void Concurrency_IsRefusedWithACodeAndTheNameOfTheTrigger(TriggerNodeConfiguration trigger, string name)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPipelineRunGuard();
        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<PipelineRunPolicyResolver>();
        Assert.Equal(PipelineRunPolicy.Parallel, resolver.Resolve(trigger));

        var error = Assert.Throws<PipelineExecutionException>(() => resolver.Resolve(trigger with
        {
            Concurrency = new TriggerConcurrencyConfiguration { WhenBusy = PipelineRunBusyBehavior.Wait }
        }));

        Assert.StartsWith(PipelineRunPolicyResolver.NotSupportedErrorCode, error.Message);
        Assert.Contains(name, error.Message);
    }
}
