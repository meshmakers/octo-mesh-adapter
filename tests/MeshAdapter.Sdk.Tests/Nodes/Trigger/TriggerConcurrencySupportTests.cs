using System.Reflection;
using Meshmakers.Octo.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace MeshAdapter.Sdk.Tests.Nodes.Trigger;

/// <summary>
///     Whether a trigger can deal with a refused start (<c>concurrency</c>, AB#11359) is decided for each of them. A new
///     trigger fails here until it is in the list or carries <see cref="NodeConcurrencyNotSupportedAttribute" />.
/// </summary>
public class TriggerConcurrencySupportTests
{
    /// <summary>
    ///     A refused start of these is visible, and it is neither made up later nor run twice nor lost without a trace. Keep
    ///     the table in docs/run-concurrency.md of octo-communication-sdk and the documentation in step.
    /// </summary>
    private static readonly string[] Supported =
    [
        "FromHttpRequest@1",
        "FromNotificationSchedule@1",
        "FromPipelineTriggerEvent@1",
        "FromWatchRtEntity@1"
    ];

    [Fact]
    public void EveryTrigger_SupportsTheSettingOrRefusesIt()
    {
        var triggers = typeof(FromEmailNodeConfiguration).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(ITriggerNodeConfiguration)))
            .Where(t => t.GetCustomAttribute<NodeNameAttribute>() != null)
            .ToLookup(t => t.GetCustomAttribute<NodeConcurrencyNotSupportedAttribute>() == null, GetName);

        Assert.Equal(Supported, triggers[true].Order(StringComparer.Ordinal));
        Assert.Equal([
                "FromEmail@1", "FromMicrosoftGraph@1", "FromMicrosoftGraphEmail@1", "FromSendNotification@1", "FromSignal@1",
                "FromTeamsBot@1"
            ], triggers[false].Order(StringComparer.Ordinal));
    }

    private static string GetName(Type trigger)
    {
        var name = trigger.GetCustomAttribute<NodeNameAttribute>()!;
        return $"{name.Name}@{name.Version}";
    }
}
