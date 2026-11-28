using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Shouldly;
using Wolverine.MongoDB.Internals;
using Wolverine.MongoDB.Internals.Transport;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// The <c>mongocontrol</c> listener and transport on their own: endpoint lookup, how often a received control
/// message is deleted, and what disposing the listener leaves behind.
/// </summary>
[Collection("mongodb")]
public class control_listener_lifecycle
{
    private readonly AppFixture _fixture;
    public control_listener_lifecycle(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void try_get_endpoint_returns_null_for_a_host_that_is_not_a_node_id()
    {
        var transport = new MongoDbControlTransport(_fixture.Client.GetDatabase(AppFixture.DatabaseName), new WolverineOptions());

        transport.TryGetEndpoint(new Uri("mongocontrol://not-a-node")).ShouldBeNull();
    }

    [Fact]
    public async Task dispose_waits_for_the_poll_loop_and_releases_its_cancellation_source()
    {
        var transport = new MongoDbControlTransport(_fixture.Client.GetDatabase(AppFixture.DatabaseName), new WolverineOptions());
        var listener = new MongoDbControlListener(transport, transport.ControlEndpoint, new AckingReceiver(),
            NullLogger<MongoDbControlListener>.Instance, CancellationToken.None);

        await listener.DisposeAsync();

        privateField<Task>(listener, "_receivingLoop").IsCompleted.ShouldBeTrue();
        Should.Throw<ObjectDisposedException>(() => privateField<CancellationTokenSource>(listener, "_cancellation").Cancel());
    }

    /// <summary>
    /// The buffered receiver acknowledges every envelope it receives, which calls <c>CompleteAsync</c>; the poll
    /// also deletes the whole batch. One delete command is enough.
    /// </summary>
    [Fact]
    public async Task a_received_control_message_is_deleted_once()
    {
        var deletes = new ConcurrentQueue<string>();
        var settings = MongoClientSettings.FromConnectionString(_fixture.ConnectionString);
        settings.ClusterConfigurator = cb => cb.Subscribe<CommandStartedEvent>(e =>
        {
            if (e.CommandName == "delete"
                && e.Command.GetValue("delete", BsonNull.Value) == MongoConstants.ControlMessagesCollection)
            {
                deletes.Enqueue(e.Command.ToJson());
            }
        });
        var database = new MongoClient(settings).GetDatabase(AppFixture.DatabaseName);

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
            }).StartAsync(Ct);

        var options = new WolverineOptions();
        var transport = new MongoDbControlTransport(database, options);
        await transport.InitializeAsync(host.Services.GetRequiredService<IWolverineRuntime>());

        var envelope = new Envelope { Id = Guid.NewGuid(), Data = [1, 2, 3], MessageType = "control-probe" };
        await transport.Messages.InsertOneAsync(
            ControlMessageDocument.For(envelope, options.UniqueNodeId, DateTime.UtcNow.AddSeconds(30)), cancellationToken: Ct);

        var listener = new MongoDbControlListener(transport, transport.ControlEndpoint, new AckingReceiver(),
            NullLogger<MongoDbControlListener>.Instance, CancellationToken.None);
        try
        {
            var filter = Builders<ControlMessageDocument>.Filter.Eq(x => x.Id, envelope.Id);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (await transport.Messages.CountDocumentsAsync(filter, cancellationToken: Ct) > 0)
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, "the control message was never deleted");
                await Task.Delay(100, Ct);
            }

            // Leave time for a second delete to arrive, if one is coming.
            await Task.Delay(1500, Ct);
        }
        finally
        {
            await listener.DisposeAsync();
            await transport.DisposeAsync();
        }

        // Nothing else uses this client, and the listener polls a node id of its own.
        deletes.Count.ShouldBe(1, string.Join(Environment.NewLine, deletes));
    }

    private static T privateField<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    /// <summary>Acknowledges each envelope on receipt, as <c>BufferedReceiver</c> does.</summary>
    private sealed class AckingReceiver : IReceiver
    {
        public async ValueTask ReceivedAsync(IListener listener, Envelope[] messages)
        {
            foreach (var envelope in messages) await listener.CompleteAsync(envelope);
        }

        public ValueTask ReceivedAsync(IListener listener, Envelope envelope) => listener.CompleteAsync(envelope);
        public ValueTask DrainAsync() => ValueTask.CompletedTask;
        public IHandlerPipeline Pipeline => null!;
        public void Dispose() { }
    }
}
