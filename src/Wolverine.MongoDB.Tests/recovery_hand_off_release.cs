using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.MongoDB.Internals;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// Orphan recovery claims rows for this node before it hands them to a listener or a sender. When the hand-off fails,
/// the rows the listener or sender never took must go back to any node, because no recovery path releases a row that a
/// live node owns. A row the listener or sender did take must stay owned, or another node would process it again.
/// </summary>
[Collection("mongodb")]
public class recovery_hand_off_release
{
    private readonly AppFixture _fixture;
    public recovery_hand_off_release(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task rows_claimed_for_a_listener_that_refuses_them_are_released_again()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var listener = new Uri("local://refused");
        var ids = await storeIncomingAsync(store, listener, 3);

        // The listener takes the first envelope it is offered and throws on the second, as a local queue does when it
        // stops part way through a batch.
        var accepted = new List<Guid>();
        var (circuit, circuitStub) = Stub<IListenerCircuit>.Create();
        circuitStub.Members["get_Status"] = _ => ListeningStatus.Accepting;
        circuitStub.Members["EnqueueDirectlyAsync"] = args =>
        {
            foreach (var envelope in (IEnumerable<Envelope>)args![0]!)
            {
                if (accepted.Count == 1) return Task.FromException(new InvalidOperationException("the listener was torn down"));
                accepted.Add(envelope.Id);
            }

            return Task.CompletedTask;
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["FindListenerCircuit"] = _ => circuit;
        var settings = new DurabilitySettings();
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedIncomingAsync(runtimeFor(endpoints, settings, errors), CancellationToken.None);

        accepted.Count.ShouldBe(1);
        var owners = await incomingOwners(store, ids);
        owners[accepted[0]].ShouldBe(settings.AssignedNodeNumber, "the listener took this one, so releasing it would run it twice");
        owners.Where(x => x.Key != accepted[0]).ShouldAllBe(x => x.Value == MongoConstants.AnyNode);
        errors.ShouldHaveSingleItem().ShouldContain(listener.ToString());
    }

    [Fact]
    public async Task rows_claimed_for_a_sender_that_fails_are_released_after_the_failing_envelope()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var destination = new Uri("local://unsendable");
        var ids = await storeOutgoingAsync(store, destination, 3);

        // The sender takes the first envelope and throws on the second. It may already hold the second one, so only
        // the envelopes it was never offered may go back to any node.
        var offered = new List<Guid>();
        var (sender, senderStub) = Stub<ISendingAgent>.Create();
        senderStub.Members["get_Latched"] = _ => false;
        senderStub.Members["get_Destination"] = _ => destination;
        senderStub.Members["EnqueueOutgoingAsync"] = args =>
        {
            offered.Add(((Envelope)args![0]!).Id);
            return offered.Count == 2
                ? ValueTask.FromException(new InvalidOperationException("the sender was torn down"))
                : ValueTask.CompletedTask;
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["GetOrBuildSendingAgent"] = _ => sender;
        var settings = new DurabilitySettings();
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedOutgoingAsync(runtimeFor(endpoints, settings, errors), CancellationToken.None);

        offered.Count.ShouldBe(2);
        var owners = await outgoingOwners(store, ids);
        foreach (var id in offered)
        {
            owners[id].ShouldBe(settings.AssignedNodeNumber, "the sender may hold this one, so releasing it could send it twice");
        }

        owners.Where(x => !offered.Contains(x.Key)).ShouldAllBe(x => x.Value == MongoConstants.AnyNode);
        errors.ShouldHaveSingleItem().ShouldContain(destination.ToString());
    }

    [Fact]
    public async Task the_inbox_release_leaves_a_row_that_another_node_owns_by_now()
    {
        var ct = TestContext.Current.CancellationToken;
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var listener = new Uri("local://taken-elsewhere");
        var ids = await storeIncomingAsync(store, listener, 3);

        // The listener refuses the first envelope. Before it does, another node takes one of the rows this pass claimed.
        var stolen = Guid.Empty;
        var (circuit, circuitStub) = Stub<IListenerCircuit>.Create();
        circuitStub.Members["get_Status"] = _ => ListeningStatus.Accepting;
        circuitStub.Members["EnqueueDirectlyAsync"] = args =>
        {
            var offered = ((IEnumerable<Envelope>)args![0]!).Single().Id;
            stolen = ids.First(x => x != offered);
            store.Incoming.UpdateOne(Builders<IncomingMessage>.Filter.Eq(x => x.EnvelopeId, stolen),
                Builders<IncomingMessage>.Update.Set(x => x.OwnerId, OtherNode), cancellationToken: ct);
            return Task.FromException(new InvalidOperationException("the listener was torn down"));
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["FindListenerCircuit"] = _ => circuit;
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedIncomingAsync(runtimeFor(endpoints, new DurabilitySettings(), errors), CancellationToken.None);

        var owners = await incomingOwners(store, ids);
        owners[stolen].ShouldBe(OtherNode);
        owners.Where(x => x.Key != stolen).ShouldAllBe(x => x.Value == MongoConstants.AnyNode);
        errors.ShouldHaveSingleItem().ShouldContain(listener.ToString());
    }

    [Fact]
    public async Task the_outbox_release_leaves_a_row_that_another_node_owns_by_now()
    {
        var ct = TestContext.Current.CancellationToken;
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var destination = new Uri("local://sent-elsewhere");
        var ids = await storeOutgoingAsync(store, destination, 3);

        // The sender throws on the first envelope. Before it does, another node takes one of the other rows.
        var offered = Guid.Empty;
        var stolen = Guid.Empty;
        var (sender, senderStub) = Stub<ISendingAgent>.Create();
        senderStub.Members["get_Latched"] = _ => false;
        senderStub.Members["get_Destination"] = _ => destination;
        senderStub.Members["EnqueueOutgoingAsync"] = args =>
        {
            offered = ((Envelope)args![0]!).Id;
            stolen = ids.First(x => x != offered);
            store.Outgoing.UpdateOne(Builders<OutgoingMessage>.Filter.Eq(x => x.Id, stolen),
                Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, OtherNode), cancellationToken: ct);
            return ValueTask.FromException(new InvalidOperationException("the sender was torn down"));
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["GetOrBuildSendingAgent"] = _ => sender;
        var settings = new DurabilitySettings();
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedOutgoingAsync(runtimeFor(endpoints, settings, errors), CancellationToken.None);

        var owners = await outgoingOwners(store, ids);
        owners[offered].ShouldBe(settings.AssignedNodeNumber, "the sender may hold this one, so releasing it could send it twice");
        owners[stolen].ShouldBe(OtherNode);
        owners.Where(x => x.Key != offered && x.Key != stolen).ShouldAllBe(x => x.Value == MongoConstants.AnyNode);
        errors.ShouldHaveSingleItem().ShouldContain(destination.ToString());
    }

    [Fact]
    public async Task a_stop_during_the_inbox_hand_off_releases_the_rest_and_logs_no_error()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var listener = new Uri("local://stopping");
        var ids = await storeIncomingAsync(store, listener, 3);

        // The host stops while the listener takes the first envelope.
        using var stopping = new CancellationTokenSource();
        var accepted = new List<Guid>();
        var (circuit, circuitStub) = Stub<IListenerCircuit>.Create();
        circuitStub.Members["get_Status"] = _ => ListeningStatus.Accepting;
        circuitStub.Members["EnqueueDirectlyAsync"] = args =>
        {
            accepted.AddRange(((IEnumerable<Envelope>)args![0]!).Select(x => x.Id));
            stopping.Cancel();
            return Task.CompletedTask;
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["FindListenerCircuit"] = _ => circuit;
        var settings = new DurabilitySettings();
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedIncomingAsync(runtimeFor(endpoints, settings, errors), stopping.Token);

        accepted.Count.ShouldBe(1);
        var owners = await incomingOwners(store, ids);
        owners[accepted[0]].ShouldBe(settings.AssignedNodeNumber);
        owners.Where(x => x.Key != accepted[0]).ShouldAllBe(x => x.Value == MongoConstants.AnyNode);
        errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_stop_during_the_outbox_hand_off_releases_the_rest_and_logs_no_error()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var destination = new Uri("local://stopping-sender");
        var ids = await storeOutgoingAsync(store, destination, 3);

        // The host stops while the sender takes the first envelope.
        using var stopping = new CancellationTokenSource();
        var offered = new List<Guid>();
        var (sender, senderStub) = Stub<ISendingAgent>.Create();
        senderStub.Members["get_Latched"] = _ => false;
        senderStub.Members["get_Destination"] = _ => destination;
        senderStub.Members["EnqueueOutgoingAsync"] = args =>
        {
            offered.Add(((Envelope)args![0]!).Id);
            stopping.Cancel();
            return ValueTask.CompletedTask;
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["GetOrBuildSendingAgent"] = _ => sender;
        var settings = new DurabilitySettings();
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedOutgoingAsync(runtimeFor(endpoints, settings, errors), stopping.Token);

        offered.Count.ShouldBe(1);
        var owners = await outgoingOwners(store, ids);
        owners[offered[0]].ShouldBe(settings.AssignedNodeNumber);
        owners.Where(x => x.Key != offered[0]).ShouldAllBe(x => x.Value == MongoConstants.AnyNode);
        errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_stop_while_the_outbox_claim_is_on_the_wire_releases_the_claimed_rows()
    {
        await _fixture.ClearAll();
        var destination = new Uri("local://stopping-claim");
        var ids = await storeOutgoingAsync(_fixture.BuildMessageStore(), destination, 3);

        // The host stops once the claim has reached the server, so the server applies it while the pass waits for the reply.
        using var stopping = new CancellationTokenSource();
        var settings = MongoClientSettings.FromConnectionString(_fixture.ConnectionString);
        settings.ClusterConfigurator = cb => cb.Subscribe<CommandStartedEvent>(e =>
        {
            if (e.CommandName == "update" && e.Command["update"] == MongoConstants.OutgoingCollection) stopping.Cancel();
        });
        using var client = new MongoClient(settings);
        var store = new MongoDbMessageStore(client, AppFixture.DatabaseName, new WolverineOptions());

        var offered = new List<Guid>();
        var (sender, senderStub) = Stub<ISendingAgent>.Create();
        senderStub.Members["get_Latched"] = _ => false;
        senderStub.Members["get_Destination"] = _ => destination;
        senderStub.Members["EnqueueOutgoingAsync"] = args =>
        {
            offered.Add(((Envelope)args![0]!).Id);
            return ValueTask.CompletedTask;
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["GetOrBuildSendingAgent"] = _ => sender;
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedOutgoingAsync(runtimeFor(endpoints, new DurabilitySettings(), errors), stopping.Token);

        stopping.IsCancellationRequested.ShouldBeTrue();
        offered.ShouldBeEmpty();
        (await outgoingOwners(store, ids)).Values.ShouldAllBe(x => x == MongoConstants.AnyNode);
        errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_inbox_release_finds_a_row_whose_envelope_the_listener_rewrote()
    {
        await _fixture.ClearAll();
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = MessageIdentity.IdAndDestination;
        var store = new MongoDbMessageStore(_fixture.Client, AppFixture.DatabaseName, options);
        var listener = new Uri("local://rewritten");
        var ids = await storeIncomingAsync(store, listener, 2);

        // In this mode the inbox key includes the destination. The listener marks the envelope received, which sets its
        // destination, and then throws.
        var (circuit, circuitStub) = Stub<IListenerCircuit>.Create();
        circuitStub.Members["get_Status"] = _ => ListeningStatus.Accepting;
        circuitStub.Members["EnqueueDirectlyAsync"] = args =>
        {
            ((IEnumerable<Envelope>)args![0]!).Single().Destination = new Uri("local://somewhere-else");
            return Task.FromException(new InvalidOperationException("the listener was torn down"));
        };

        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["FindListenerCircuit"] = _ => circuit;
        var errors = new ConcurrentQueue<string>();

        await store.RecoverOrphanedIncomingAsync(runtimeFor(endpoints, new DurabilitySettings(), errors), CancellationToken.None);

        (await incomingOwners(store, ids)).Values.ShouldAllBe(x => x == MongoConstants.AnyNode);
        errors.ShouldHaveSingleItem().ShouldContain(listener.ToString());
    }

    // The number of another live node. The store's own number is a random hash, so the two do not meet in practice.
    private const int OtherNode = 4242;

    private static async Task<List<Guid>> storeIncomingAsync(MongoDbMessageStore store, Uri listener, int count)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = listener;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = MongoConstants.AnyNode;
            await store.Inbox.StoreIncomingAsync(envelope);
            ids.Add(envelope.Id);
        }

        return ids;
    }

    private static async Task<List<Guid>> storeOutgoingAsync(MongoDbMessageStore store, Uri destination, int count)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = destination;
            envelope.DeliverBy = DateTimeOffset.UtcNow.AddMinutes(5);
            await store.Outbox.StoreOutgoingAsync(envelope, MongoConstants.AnyNode);
            ids.Add(envelope.Id);
        }

        return ids;
    }

    private static async Task<Dictionary<Guid, int>> incomingOwners(MongoDbMessageStore store, List<Guid> ids)
        => (await store.Incoming.Find(Builders<IncomingMessage>.Filter.In(x => x.EnvelopeId, ids))
            .ToListAsync(TestContext.Current.CancellationToken)).ToDictionary(x => x.EnvelopeId, x => x.OwnerId);

    private static async Task<Dictionary<Guid, int>> outgoingOwners(MongoDbMessageStore store, List<Guid> ids)
        => (await store.Outgoing.Find(Builders<OutgoingMessage>.Filter.In(x => x.Id, ids))
            .ToListAsync(TestContext.Current.CancellationToken)).ToDictionary(x => x.Id, x => x.OwnerId);

    private static IWolverineRuntime runtimeFor(IEndpointCollection endpoints, DurabilitySettings settings,
        ConcurrentQueue<string> errors)
    {
        var (runtime, runtimeStub) = Stub<IWolverineRuntime>.Create();
        runtimeStub.Members["get_Endpoints"] = _ => endpoints;
        runtimeStub.Members["get_DurabilitySettings"] = _ => settings;
        var loggerFactory = LoggerFactory.Create(x => x.AddProvider(new ErrorCapture(errors, typeof(MongoDbMessageStore).Namespace!)));
        runtimeStub.Members["get_LoggerFactory"] = _ => loggerFactory;
        return runtime;
    }
}

/// <summary>
/// A stand-in for an interface that answers only the members a test sets up and throws for any other.
/// </summary>
internal class Stub<T> : DispatchProxy where T : class
{
    public readonly Dictionary<string, Func<object?[]?, object?>> Members = new();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
        => Members.TryGetValue(method!.Name, out var member) ? member(args) : throw new NotSupportedException(method.Name);

    public static (T Proxy, Stub<T> Stub) Create()
    {
        var proxy = Create<T, Stub<T>>();
        return (proxy, (Stub<T>)(object)proxy);
    }
}
