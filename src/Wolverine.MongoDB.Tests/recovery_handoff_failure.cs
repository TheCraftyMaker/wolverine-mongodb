using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.MongoDB.Internals;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// Orphan recovery claims rows for this node before it hands them to a listener or a sender. When the hand-off
/// fails, the rows the listener or sender never took must go back to "any node": no later pass releases a row that
/// a live node owns.
/// </summary>
[Collection("mongodb")]
public class recovery_handoff_failure
{
    private readonly AppFixture _fixture;
    public recovery_handoff_failure(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public class Stub<T> : DispatchProxy where T : class
    {
        public readonly Dictionary<string, Func<object?[]?, object?>> Members = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => Members.TryGetValue(method!.Name, out var f) ? f(args) : throw new NotSupportedException(method.Name);

        public static (T Proxy, Stub<T> Stub) Create()
        {
            var proxy = Create<T, Stub<T>>();
            return (proxy, (Stub<T>)(object)proxy);
        }
    }

    private static (IWolverineRuntime Runtime, Stub<IEndpointCollection> Endpoints) buildRuntime(DurabilitySettings settings)
    {
        var (endpoints, endpointsStub) = Stub<IEndpointCollection>.Create();
        endpointsStub.Members["IsSingleNodeListener"] = _ => false;
        endpointsStub.Members["GlobalPartitionSlotFor"] = _ => null;
        var (runtime, runtimeStub) = Stub<IWolverineRuntime>.Create();
        runtimeStub.Members["get_Endpoints"] = _ => endpoints;
        runtimeStub.Members["get_DurabilitySettings"] = _ => settings;
        runtimeStub.Members["get_LoggerFactory"] = _ => NullLoggerFactory.Instance;
        return (runtime, endpointsStub);
    }

    private async Task<(MongoDbMessageStore Store, Envelope[] Envelopes)> storeIncoming(Uri listener, int count)
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var envelopes = new Envelope[count];
        for (var i = 0; i < count; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = listener;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = 0;
            await store.Inbox.StoreIncomingAsync(envelope);
            envelopes[i] = envelope;
        }

        return (store, envelopes);
    }

    private static async Task<int> ownerOfIncoming(MongoDbMessageStore store, Envelope envelope)
        => (await store.Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id).OwnerId;

    private static IListenerCircuit circuit(Func<IReadOnlyList<Envelope>, Task> enqueue)
    {
        var (proxy, stub) = Stub<IListenerCircuit>.Create();
        stub.Members["get_Status"] = _ => ListeningStatus.Accepting;
        stub.Members["EnqueueDirectlyAsync"] = args => enqueue((IReadOnlyList<Envelope>)args![0]!);
        return proxy;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task rows_of_a_listener_that_owns_its_inbox_recovery_are_left_alone(bool singleNodeListener)
    {
        var listener = new Uri("local://partition-companion");
        var (store, envelopes) = await storeIncoming(listener, 1);
        var (runtime, endpoints) = buildRuntime(new DurabilitySettings());
        var enqueued = new List<Envelope>();
        endpoints.Members["FindListenerCircuit"] = _ => circuit(batch =>
        {
            enqueued.AddRange(batch);
            return Task.CompletedTask;
        });
        endpoints.Members["IsSingleNodeListener"] = _ => singleNodeListener;
        endpoints.Members["GlobalPartitionSlotFor"] = _ => singleNodeListener ? null : new Uri("rabbitmq://queue/slot3");

        await store.RecoverOrphanedIncomingAsync(runtime, Ct);

        enqueued.ShouldBeEmpty();
        (await ownerOfIncoming(store, envelopes[0])).ShouldBe(0);
    }

    [Fact]
    public async Task rows_claimed_for_a_listener_that_refuses_them_are_released_again()
    {
        var listener = new Uri("local://refused");
        var (store, envelopes) = await storeIncoming(listener, 1);
        var settings = new DurabilitySettings();
        var (runtime, endpoints) = buildRuntime(settings);
        endpoints.Members["FindListenerCircuit"] = _ =>
            circuit(_ => Task.FromException(new InvalidOperationException("the listener was torn down")));

        await store.RecoverOrphanedIncomingAsync(runtime, Ct);

        (await ownerOfIncoming(store, envelopes[0])).ShouldBe(0);
    }

    [Fact]
    public async Task rows_the_listener_already_took_stay_owned_when_it_refuses_a_later_one()
    {
        var listener = new Uri("local://partial");
        var (store, envelopes) = await storeIncoming(listener, 3);
        var settings = new DurabilitySettings();
        var (runtime, endpoints) = buildRuntime(settings);
        var calls = 0;
        var taken = new List<Guid>();
        endpoints.Members["FindListenerCircuit"] = _ => circuit(batch =>
        {
            if (++calls == 2)
            {
                return Task.FromException(new InvalidOperationException("the listener was torn down"));
            }

            taken.AddRange(batch.Select(x => x.Id));
            return Task.CompletedTask;
        });

        await store.RecoverOrphanedIncomingAsync(runtime, Ct);

        taken.Count.ShouldBe(1);
        foreach (var envelope in envelopes)
        {
            var owner = await ownerOfIncoming(store, envelope);
            owner.ShouldBe(taken.Contains(envelope.Id) ? settings.AssignedNodeNumber : 0);
        }
    }

    [Fact]
    public async Task outgoing_rows_a_sender_never_took_are_released_again()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var destination = new Uri("local://refused-sender");
        var envelopes = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = destination;
            await store.Outbox.StoreOutgoingAsync(envelope, 0);
            envelopes.Add(envelope);
        }

        var settings = new DurabilitySettings();
        var (runtime, endpoints) = buildRuntime(settings);
        var (agent, agentStub) = Stub<ISendingAgent>.Create();
        var taken = new List<Guid>();
        agentStub.Members["get_Latched"] = _ => false;
        agentStub.Members["get_Destination"] = _ => destination;
        agentStub.Members["EnqueueOutgoingAsync"] = args =>
        {
            var envelope = (Envelope)args![0]!;
            if (taken.Count == 1)
            {
                return ValueTask.FromException(new InvalidOperationException("the sender was torn down"));
            }

            taken.Add(envelope.Id);
            return ValueTask.CompletedTask;
        };
        endpoints.Members["GetOrBuildSendingAgent"] = _ => agent;

        await store.RecoverOrphanedOutgoingAsync(runtime, Ct);

        var owners = (await store.Admin.AllOutgoingAsync()).ToDictionary(x => x.Id, x => x.OwnerId);
        owners[taken[0]].ShouldBe(settings.AssignedNodeNumber);
        // The row whose hand-off threw may already be with the sender, so it stays owned; the rest are released.
        var released = envelopes.Where(x => owners[x.Id] == 0).ToList();
        released.Count.ShouldBe(1);
        owners.Values.Count(x => x == settings.AssignedNodeNumber).ShouldBe(2);
    }
}
