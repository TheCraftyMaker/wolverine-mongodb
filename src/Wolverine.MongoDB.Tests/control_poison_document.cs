using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.MongoDB.Internals;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

public record ControlPing(Guid Id);

[WolverineIgnore]
public static class ControlPingHandler
{
    private static readonly ConcurrentDictionary<Guid, int> _deliveries = new();

    public static int Deliveries(Guid id) => _deliveries.GetValueOrDefault(id);

    public static void Handle(ControlPing ping) => _deliveries.AddOrUpdate(ping.Id, 1, (_, n) => n + 1);
}

[Trait("Category", "multinode")]
[Collection("mongodb")]
public class control_poison_document
{
    private readonly AppFixture _fixture;

    public control_poison_document(AppFixture fixture) => _fixture = fixture;

    private Task<IHost> startNode(string serviceName) => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.ServiceName = serviceName;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ControlPingHandler));
            opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
            opts.UseMongoDbPersistence(AppFixture.DatabaseName);
        }).StartAsync(TestContext.Current.CancellationToken);

    private async Task<(int Deliveries, long Remaining)> sendOnePing(bool poisonFirst, int waitSeconds)
    {
        await _fixture.ClearAll();
        var sender = await startNode("Sender");
        var receiver = await startNode("Receiver");
        try
        {
            var receiverNode = receiver.GetRuntime().Options.UniqueNodeId;
            var messages = _fixture.Client.GetDatabase(AppFixture.DatabaseName)
                .GetCollection<ControlMessageDocument>(MongoConstants.ControlMessagesCollection);

            Guid poisonId = Guid.NewGuid();
            if (poisonFirst)
            {
                await messages.InsertOneAsync(new ControlMessageDocument
                {
                    Id = poisonId, NodeId = receiverNode, MessageType = "corrupt", Body = [1, 2, 3],
                    Posted = DateTime.UtcNow, Expires = DateTime.UtcNow.AddSeconds(30)
                }, cancellationToken: TestContext.Current.CancellationToken);
            }

            var ping = new ControlPing(Guid.NewGuid());
            await sender.Services.GetRequiredService<IMessageBus>()
                .EndpointFor(new Uri($"mongocontrol://{receiverNode}")).SendAsync(ping);

            await Task.Delay(TimeSpan.FromSeconds(waitSeconds), TestContext.Current.CancellationToken);
            var remaining = await messages.CountDocumentsAsync(x => x.Id == poisonId,
                cancellationToken: TestContext.Current.CancellationToken);
            return (ControlPingHandler.Deliveries(ping.Id), remaining);
        }
        finally
        {
            await sender.StopAsync(TestContext.Current.CancellationToken);
            sender.Dispose();
            await receiver.StopAsync(TestContext.Current.CancellationToken);
            receiver.Dispose();
        }
    }

    [Fact]
    public async Task a_control_message_is_delivered_once()
    {
        var (deliveries, _) = await sendOnePing(poisonFirst: false, waitSeconds: 6);
        deliveries.ShouldBe(1);
    }

    [Fact]
    public async Task one_undeserializable_control_document_does_not_block_the_queue()
    {
        var (deliveries, remaining) = await sendOnePing(poisonFirst: true, waitSeconds: 8);
        deliveries.ShouldBe(1);
        remaining.ShouldBe(0);
    }
}
