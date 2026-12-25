using System.Text.Json.Nodes;
using FakeItEasy;
using Meshmakers.Octo.Common.DistributionEventHub.Configuration.Options;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.Services;
using Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Trigger;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.RabbitMq;
using Xunit;

namespace MeshAdapter.Sdk.IntegrationTests.Nodes.Trigger;

/// <summary>
///     AB#11755: the notifications of identity-services and common-services are <b>published</b>
///     (<see cref="IDistributionEventHubService.PublishAsync{T}" />), never sent to the per-data-flow address of the
///     <c>FromSendNotification@1</c> endpoint. The endpoint receives them through the binding of its queue to the exchange
///     of the message type; it is registered exclusive by design, and that registration must keep the binding. This is
///     the contract of the mesh adapter towards its publishers, tested against a real broker with a real event hub on
///     both sides (the publisher is a second host that only publishes).
/// </summary>
[Trait("Category", "Integration")]
public sealed class FromSendNotificationPublishedMessageTests : IAsyncLifetime
{
    private const string TenantId = "Tenant-AB11755";

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:3-management")
        .WithUsername("guest")
        .WithPassword("guest")
        .Build();

    private readonly string _prefix = $"ab11755-{Guid.NewGuid():N}"[..20];
    private readonly List<ServiceProvider> _hubs = [];

    public async ValueTask InitializeAsync() => await _rabbit.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        foreach (var hub in _hubs)
        {
            try
            {
                await hub.GetRequiredService<IEventHubControl>().StopAsync();
            }
            catch
            {
                // The hub of a test that failed before it started.
            }

            await hub.DisposeAsync();
        }

        await _rabbit.DisposeAsync();
    }

    [Fact]
    public async Task FromSendNotification_ReceivesANotificationThatIsPublishedByMessageType()
    {
        var consumerHub = await StartHubAsync("Adapter");
        var publisherHub = await StartHubAsync("Identity");
        var received = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = CreateTriggerContext(received);

        await new FromSendNotificationNode(consumerHub.GetRequiredService<IEventHubControl>()).StartAsync(context);

        var message = new SendNotificationsRequest(TenantId)
        {
            Notifications = [new DistNotificationDto("Your code", "123456", "user@example.org", null, null)]
        };

        // The endpoint binds its queue a moment after the registration returns: publish until it is there. A message
        // published before the binding exists is dropped by the broker, so the first one that arrives proves the binding.
        var input = await PublishUntilReceivedAsync(publisherHub, message, received);

        var notification = Assert.Single(input.AsArray());
        Assert.Equal("Your code", notification!["subject"]?.GetValue<string>());
        Assert.Equal("user@example.org", notification["recipient"]?.GetValue<string>());
    }

    [Fact]
    public async Task FromSendNotification_DropsANotificationOfAnotherTenantThatIsPublishedByMessageType()
    {
        var consumerHub = await StartHubAsync("Adapter");
        var publisherHub = await StartHubAsync("Identity");
        var received = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await new FromSendNotificationNode(consumerHub.GetRequiredService<IEventHubControl>())
            .StartAsync(CreateTriggerContext(received));

        var foreign = new SendNotificationsRequest("Another-Tenant")
        {
            Notifications = [new DistNotificationDto("Foreign", "x", "other@example.org", null, null)]
        };
        var own = new SendNotificationsRequest(TenantId)
        {
            Notifications = [new DistNotificationDto("Own", "x", "user@example.org", null, null)]
        };

        // Both messages travel the same exchange and queue in order: once the own one arrives, the foreign one before it
        // has been handled, so the pipeline must have seen the own notification only.
        var service = publisherHub.GetRequiredService<IDistributionEventHubService>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!received.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            await service.PublishAsync(foreign, TestContext.Current.CancellationToken);
            await service.PublishAsync(own, TestContext.Current.CancellationToken);
            await Task.WhenAny(received.Task, Task.Delay(500, TestContext.Current.CancellationToken));
        }

        var input = await received.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal("Own", Assert.Single(input.AsArray())!["subject"]?.GetValue<string>());
    }

    private async Task<JsonNode> PublishUntilReceivedAsync(ServiceProvider publisherHub, SendNotificationsRequest message,
        TaskCompletionSource<JsonNode> received)
    {
        var service = publisherHub.GetRequiredService<IDistributionEventHubService>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!received.Task.IsCompleted && DateTime.UtcNow < deadline)
        {
            await service.PublishAsync(message, TestContext.Current.CancellationToken);
            await Task.WhenAny(received.Task, Task.Delay(500, TestContext.Current.CancellationToken));
        }

        return await received.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
    }

    private async Task<ServiceProvider> StartHubAsync(string name)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<DistributionEventHubOptions>(o =>
        {
            o.InstancePrefix = _prefix;
            o.BrokerHost = _rabbit.Hostname;
            o.BrokerPort = (ushort)_rabbit.GetMappedPublicPort(5672);
            o.BrokerUser = "guest";
            o.BrokerPassword = "guest";
        });
        services.AddDistributionEventHub(config =>
        {
            config.UniqueServiceAddress = $"{name}-{_prefix}";
            config.AutomaticallyStartBusDuringStartup = false;
        });

        var provider = services.BuildServiceProvider();
        _hubs.Add(provider);
        await provider.GetRequiredService<IEventHubControl>().StartAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    private static ITriggerContext CreateTriggerContext(TaskCompletionSource<JsonNode> received)
    {
        var context = A.Fake<ITriggerContext>();
        A.CallTo(() => context.TenantId).Returns(TenantId);
        A.CallTo(() => context.DataFlowRtId).Returns(OctoObjectId.GenerateNewId());
        A.CallTo(() => context.PipelineRtEntityId).Returns(
            new RtEntityId(new RtCkId<CkTypeId>("System.Communication/Pipeline"), OctoObjectId.GenerateNewId()));
        A.CallTo(() => context.StartExecutePipelineAsync(A<ExecutePipelineOptions>._, A<object?>._))
            .ReturnsLazily(call =>
            {
                received.TrySetResult((JsonNode)call.Arguments[1]!);
                return Task.FromResult(Guid.NewGuid());
            });
        A.CallTo(() => context.EndExecutePipelineAsync(A<Guid>._)).Returns(Task.FromResult<object?>(null));
        return context;
    }
}
