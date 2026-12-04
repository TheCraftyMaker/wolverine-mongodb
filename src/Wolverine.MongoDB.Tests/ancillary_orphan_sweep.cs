using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.MongoDB.Tests;

[Collection("mongodb")]
public class ancillary_orphan_sweep
{
    private readonly AppFixture _fixture;
    public ancillary_orphan_sweep(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task ancillary_sweep_must_not_release_rows_of_a_node_that_is_alive_in_the_main_store()
    {
        var main = new MongoDbMessageStore(_fixture.Client, "sweep_main", new WolverineOptions());
        var ancillary = new MongoDbMessageStore(_fixture.Client, "sweep_ancillary", new WolverineOptions())
        {
            Role = MessageStoreRole.Ancillary
        };
        await main.Admin.RebuildAsync();
        await ancillary.Admin.RebuildAsync();

        // The node is registered in the Main store.
        var liveNumber = await main.Nodes.PersistAsync(new WolverineNode
        {
            NodeId = Guid.NewGuid(), ControlUri = new Uri("dbcontrol://live"), Version = new Version(1, 0, 0)
        }, CancellationToken.None);

        // Its outbox row is in the Ancillary database.
        var inFlight = ObjectMother.Envelope();
        inFlight.Destination = new Uri("local://in-flight");
        await ancillary.Outbox.StoreOutgoingAsync(inFlight, liveNumber);

        var (runtime, stub) = Stub<IWolverineRuntime>.Create();
        stub.Members["get_DurabilitySettings"] = _ => new DurabilitySettings { Mode = DurabilityMode.Balanced };
        stub.Members["get_LoggerFactory"] = _ => NullLoggerFactory.Instance;
        stub.Members["get_Cancellation"] = _ => CancellationToken.None;
        new MongoDbDurabilityAgent(runtime, ancillary).RunsOrphanSweep.ShouldBeTrue();

        await ancillary.ReleaseDeadNodeOwnershipAsync(CancellationToken.None);
        await ancillary.ReleaseDeadNodeOwnershipAsync(CancellationToken.None);

        (await ancillary.Admin.AllOutgoingAsync()).Single(x => x.Id == inFlight.Id).OwnerId.ShouldBe(liveNumber);
    }
}
