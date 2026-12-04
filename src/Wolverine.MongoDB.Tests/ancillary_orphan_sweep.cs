using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// The dead-node sweep of an Ancillary store, which has no node documents of its own and judges liveness by the
/// Main store's nodes. Each fact reuses one store across its sweeps, because the previous dead set is per-store state.
/// </summary>
[Collection("mongodb")]
public class ancillary_orphan_sweep
{
    private readonly AppFixture _fixture;
    public ancillary_orphan_sweep(AppFixture fixture) => _fixture = fixture;

    private const string MainDatabase = "sweep_main";
    private const string AncillaryDatabase = "sweep_ancillary";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(MongoDbMessageStore Main, MongoDbMessageStore Ancillary)> BuildStores()
    {
        var main = new MongoDbMessageStore(_fixture.Client, MainDatabase, new WolverineOptions());
        var ancillary = new MongoDbMessageStore(_fixture.Client, AncillaryDatabase, new WolverineOptions())
        {
            Role = MessageStoreRole.Ancillary
        };
        await main.Admin.RebuildAsync();
        await ancillary.Admin.RebuildAsync();
        return (main, ancillary);
    }

    private static Task<int> Register(MongoDbMessageStore main) => main.Nodes.PersistAsync(new WolverineNode
    {
        NodeId = Guid.NewGuid(),
        ControlUri = new Uri("dbcontrol://live"),
        Version = new Version(1, 0, 0)
    }, Ct);

    // A node document for a chosen number, written without the counter that PersistAsync allocates from.
    private static NodeDocument NodeDocumentFor(int nodeNumber) => new()
    {
        Id = Guid.NewGuid(),
        AssignedNodeNumber = nodeNumber,
        ControlUri = "dbcontrol://live",
        Started = DateTimeOffset.UtcNow,
        LastHealthCheck = DateTime.UtcNow
    };

    private static async Task<Envelope> StoreOutgoingOwnedBy(MongoDbMessageStore store, int ownerId)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("local://in-flight");
        await store.Outbox.StoreOutgoingAsync(envelope, ownerId);
        return envelope;
    }

    private static async Task<Envelope> StoreIncomingOwnedBy(MongoDbMessageStore store, int ownerId)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("local://in-flight-in");
        envelope.OwnerId = ownerId;
        await store.Inbox.StoreIncomingAsync(envelope);
        return envelope;
    }

    private static async Task<int> OutgoingOwnerOf(MongoDbMessageStore store, Guid id)
        => (await store.Admin.AllOutgoingAsync()).Single(x => x.Id == id).OwnerId;

    private static async Task<int> IncomingOwnerOf(MongoDbMessageStore store, Guid id)
        => (await store.Admin.AllIncomingAsync()).Single(x => x.Id == id).OwnerId;

    private static MongoDbDurabilityAgent AgentFor(MongoDbMessageStore store, IMessageStore mainStore)
    {
        var (runtime, stub) = Stub<IWolverineRuntime>.Create();
        stub.Members["get_DurabilitySettings"] = _ => new DurabilitySettings { Mode = DurabilityMode.Balanced };
        stub.Members["get_LoggerFactory"] = _ => NullLoggerFactory.Instance;
        stub.Members["get_Cancellation"] = _ => CancellationToken.None;
        stub.Members["get_Storage"] = _ => mainStore;
        return new MongoDbDurabilityAgent(runtime, store);
    }

    [Fact]
    public async Task ancillary_sweep_must_not_release_rows_of_a_node_that_is_alive_in_the_main_store()
    {
        var (main, ancillary) = await BuildStores();

        // The node is registered in the Main store.
        var liveNumber = await Register(main);

        // Its outbox row is in the Ancillary database.
        var inFlight = await StoreOutgoingOwnedBy(ancillary, liveNumber);

        var agent = AgentFor(ancillary, main);
        agent.RunsOrphanSweep.ShouldBeTrue();

        await agent.SweepOrphanedOwnershipAsync(Ct);
        await agent.SweepOrphanedOwnershipAsync(Ct);

        (await OutgoingOwnerOf(ancillary, inFlight.Id)).ShouldBe(liveNumber);
    }

    [Fact]
    public async Task ancillary_sweep_releases_the_rows_of_a_node_gone_from_the_main_store_after_two_sweeps()
    {
        var (main, ancillary) = await BuildStores();
        var liveNumber = await Register(main);
        var deadNode = new WolverineNode
        {
            NodeId = Guid.NewGuid(),
            ControlUri = new Uri("dbcontrol://dead"),
            Version = new Version(1, 0, 0)
        };
        var deadNumber = await main.Nodes.PersistAsync(deadNode, Ct);

        var liveRow = await StoreOutgoingOwnedBy(ancillary, liveNumber);
        var deadIncoming = await StoreIncomingOwnedBy(ancillary, deadNumber);
        var deadOutgoing = await StoreOutgoingOwnedBy(ancillary, deadNumber);

        // The node document goes from the Main store; its rows in the Ancillary database stay owned.
        await main.Nodes.DeleteAsync(deadNode.NodeId, deadNumber);
        var agent = AgentFor(ancillary, main);

        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(0, "first observation only");
        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(2);

        (await IncomingOwnerOf(ancillary, deadIncoming.Id)).ShouldBe(MongoConstants.AnyNode);
        (await OutgoingOwnerOf(ancillary, deadOutgoing.Id)).ShouldBe(MongoConstants.AnyNode);
        (await OutgoingOwnerOf(ancillary, liveRow.Id)).ShouldBe(liveNumber);
    }

    [Fact]
    public async Task ancillary_sweep_releases_nothing_when_the_main_store_has_no_live_nodes()
    {
        var (main, ancillary) = await BuildStores();
        var row = await StoreOutgoingOwnedBy(ancillary, 7);
        var agent = AgentFor(ancillary, main);

        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(0);
        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(0);

        (await OutgoingOwnerOf(ancillary, row.Id)).ShouldBe(7);
    }

    [Fact]
    public async Task ancillary_sweep_releases_nothing_when_the_main_store_lookup_fails()
    {
        var (_, ancillary) = await BuildStores();
        var row = await StoreIncomingOwnedBy(ancillary, 7);

        var (nodes, stub) = Stub<INodeAgentPersistence>.Create();
        stub.Members[nameof(INodeAgentPersistence.LoadAllNodesAsync)] =
            _ => Task.FromException<IReadOnlyList<WolverineNode>>(new InvalidOperationException("Main store unreachable"));

        await Should.ThrowAsync<InvalidOperationException>(() => ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes));
        await Should.ThrowAsync<InvalidOperationException>(() => ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes));

        (await IncomingOwnerOf(ancillary, row.Id)).ShouldBe(7);
    }

    [Fact]
    public async Task ancillary_sweep_releases_nothing_when_no_main_store_is_given()
    {
        var (_, ancillary) = await BuildStores();
        var row = await StoreIncomingOwnedBy(ancillary, 7);

        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct)).ShouldBe(0);
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct)).ShouldBe(0);

        (await IncomingOwnerOf(ancillary, row.Id)).ShouldBe(7);
    }

    [Fact]
    public async Task ancillary_sweep_does_not_release_a_node_whose_document_lands_after_a_higher_numbered_one()
    {
        var (main, ancillary) = await BuildStores();
        var mainNodes = _fixture.Client.GetDatabase(MainDatabase).GetCollection<NodeDocument>(MongoConstants.NodeCollection);
        var agent = AgentFor(ancillary, main);

        // Node 2 is registered and owns a row, so the first sweep looks up the Main store and sees only node 2.
        await mainNodes.InsertOneAsync(NodeDocumentFor(2), cancellationToken: Ct);
        await StoreOutgoingOwnedBy(ancillary, 2);
        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(0);

        // Node 1 took its number first but writes its document later, then claims rows. A live list kept from the first
        // sweep would judge node 1 dead even below that list's highest number, and release its rows on the next sweep.
        await mainNodes.InsertOneAsync(NodeDocumentFor(1), cancellationToken: Ct);
        var incoming = await StoreIncomingOwnedBy(ancillary, 1);
        var outgoing = await StoreOutgoingOwnedBy(ancillary, 1);

        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(0);
        (await agent.SweepOrphanedOwnershipAsync(Ct)).ShouldBe(0);

        (await IncomingOwnerOf(ancillary, incoming.Id)).ShouldBe(1);
        (await OutgoingOwnerOf(ancillary, outgoing.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ancillary_sweep_reads_the_owned_rows_before_the_live_nodes()
    {
        var (_, ancillary) = await BuildStores();
        const int liveNumber = 1;
        const int lateOwner = 777;
        var liveRow = await StoreOutgoingOwnedBy(ancillary, liveNumber);
        Envelope? lateRow = null;

        // The first lookup writes a row for an owner the Main store does not know. A sweep that read the owned rows
        // after the live nodes would see that owner on the first sweep already and release it on the second.
        var (nodes, stub) = Stub<INodeAgentPersistence>.Create();
        stub.Members[nameof(INodeAgentPersistence.LoadAllNodesAsync)] = _ => lookUpLiveNodes();

        async Task<IReadOnlyList<WolverineNode>> lookUpLiveNodes()
        {
            lateRow ??= await StoreOutgoingOwnedBy(ancillary, lateOwner);
            return [new WolverineNode { AssignedNodeNumber = liveNumber }];
        }

        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0);
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0, "first observation only");
        (await OutgoingOwnerOf(ancillary, lateRow!.Id)).ShouldBe(lateOwner);

        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(1);
        (await OutgoingOwnerOf(ancillary, lateRow.Id)).ShouldBe(MongoConstants.AnyNode);
        (await OutgoingOwnerOf(ancillary, liveRow.Id)).ShouldBe(liveNumber);
    }

    [Fact]
    public async Task a_sweep_that_cannot_judge_liveness_keeps_the_previous_dead_set()
    {
        var (_, ancillary) = await BuildStores();
        var row = await StoreOutgoingOwnedBy(ancillary, 5);

        // The Main store answers with node 1, then with no node at all, then with node 1 again.
        var answers = new Queue<IReadOnlyList<WolverineNode>>(
        [
            [new WolverineNode { AssignedNodeNumber = 1 }],
            [],
            [new WolverineNode { AssignedNodeNumber = 1 }]
        ]);
        var (nodes, stub) = Stub<INodeAgentPersistence>.Create();
        stub.Members[nameof(INodeAgentPersistence.LoadAllNodesAsync)] = _ => Task.FromResult(answers.Dequeue());

        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0, "first observation");
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0, "no judgement");
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(1, "second observation");

        (await OutgoingOwnerOf(ancillary, row.Id)).ShouldBe(MongoConstants.AnyNode);
    }

    [Fact]
    public async Task a_sweep_that_finds_no_owned_row_forgets_the_previous_dead_set()
    {
        var (_, ancillary) = await BuildStores();
        var (nodes, stub) = Stub<INodeAgentPersistence>.Create();
        stub.Members[nameof(INodeAgentPersistence.LoadAllNodesAsync)] =
            _ => Task.FromResult<IReadOnlyList<WolverineNode>>([new WolverineNode { AssignedNodeNumber = 1 }]);

        var first = await StoreOutgoingOwnedBy(ancillary, 5);
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0, "first observation");

        await ancillary.Outbox.DeleteOutgoingAsync(first);
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0, "nothing owned");

        // Two observations of node 5 that are not consecutive do not confirm it.
        var second = await StoreOutgoingOwnedBy(ancillary, 5);
        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0);
        (await OutgoingOwnerOf(ancillary, second.Id)).ShouldBe(5);
    }

    [Fact]
    public async Task a_sweep_with_no_owned_rows_does_not_look_up_the_main_store()
    {
        var (_, ancillary) = await BuildStores();
        var unowned = ObjectMother.Envelope();
        unowned.Destination = new Uri("local://unowned");
        await ancillary.Outbox.StoreOutgoingAsync(unowned, MongoConstants.AnyNode);

        // The stub answers no member, so a lookup would throw.
        var (nodes, _) = Stub<INodeAgentPersistence>.Create();

        (await ancillary.ReleaseDeadNodeOwnershipAsync(Ct, nodes)).ShouldBe(0);
    }
}
