using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace Wolverine.MongoDB.Tests;

[Collection("mongodb")]
public class outgoing_recovery_contention
{
    private readonly AppFixture _fixture;
    public outgoing_recovery_contention(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task recovery_does_not_reassign_envelopes_claimed_by_a_competitor_mid_flight()
    {
        await _fixture.ClearAll();

        var errors = new ConcurrentQueue<string>();
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(new ErrorCapture(errors, typeof(MongoDbMessageStore).Namespace!)))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
                opts.PublishAllMessages().ToLocalQueue("contended-out").UseDurableInbox();
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var store = _fixture.BuildMessageStore();
        var destination = runtime.Endpoints
            .GetOrBuildSendingAgent(new Uri($"{TransportConstants.Local}://contended-out")).Destination;

        // Two orphaned envelopes at the same destination.
        var mine = ObjectMother.Envelope();
        mine.Destination = destination;
        mine.DeliverBy = DateTimeOffset.UtcNow.AddMinutes(5);
        await store.Outbox.StoreOutgoingAsync(mine, MongoConstants.AnyNode);

        var stolen = ObjectMother.Envelope();
        stolen.Destination = destination;
        stolen.DeliverBy = DateTimeOffset.UtcNow.AddMinutes(5);
        await store.Outbox.StoreOutgoingAsync(stolen, MongoConstants.AnyNode);

        // Simulate a competing node winning the race for one envelope between
        // this node's load and claim: flip its owner directly.
        const int competitorNode = 999;
        var outgoing = _fixture.Client.GetDatabase(AppFixture.DatabaseName)
            .GetCollection<OutgoingMessage>(MongoConstants.OutgoingCollection);
        await outgoing.UpdateOneAsync(
            Builders<OutgoingMessage>.Filter.Eq(x => x.Id, stolen.Id),
            Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, competitorNode), cancellationToken: TestContext.Current.CancellationToken);

        await store.RecoverOrphanedOutgoingAsync(runtime, CancellationToken.None);

        // The competitor's envelope must remain untouched; ours must be claimed.
        var stolenDoc = await outgoing.Find(Builders<OutgoingMessage>.Filter.Eq(x => x.Id, stolen.Id)).SingleAsync(TestContext.Current.CancellationToken);
        stolenDoc.OwnerId.ShouldBe(competitorNode,
            "an envelope owned by a live competitor must never be re-claimed");

        var mineDoc = await outgoing.Find(Builders<OutgoingMessage>.Filter.Eq(x => x.Id, mine.Id)).SingleAsync(TestContext.Current.CancellationToken);
        mineDoc.OwnerId.ShouldBe(runtime.DurabilitySettings.AssignedNodeNumber);

        // A unit that throws is logged, not rethrown, so the assertions above cannot show on their own that the pass finished.
        errors.ShouldBeEmpty();
    }

    /// <summary>
    /// The claim's modified count already says how many envelopes this node won when it won all of them or none.
    /// Only a partial win needs the re-read of which ids are now this node's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_all_or_nothing_claim_skips_the_re_read(bool competitorWinsEverything)
    {
        await _fixture.ClearAll();

        var errors = new ConcurrentQueue<string>();
        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(new ErrorCapture(errors, typeof(MongoDbMessageStore).Namespace!)))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromHours(1);
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
                opts.PublishAllMessages().ToLocalQueue("claim-out").UseDurableInbox();
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var destination = runtime.Endpoints
            .GetOrBuildSendingAgent(new Uri($"{TransportConstants.Local}://claim-out")).Destination;
        var outgoing = _fixture.Client.GetDatabase(AppFixture.DatabaseName)
            .GetCollection<OutgoingMessage>(MongoConstants.OutgoingCollection);

        var ids = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = destination;
            envelope.DeliverBy = DateTimeOffset.UtcNow.AddMinutes(5);
            await _fixture.BuildMessageStore().Outbox.StoreOutgoingAsync(envelope, MongoConstants.AnyNode);
            ids.Add(envelope.Id);
        }

        // Counts the distinct commands on the outgoing collection and, when asked, lets a competitor claim every
        // envelope just before this node's claim reaches the server.
        const int competitorNode = 999;
        var distincts = new ConcurrentQueue<string>();
        var settings = MongoClientSettings.FromConnectionString(_fixture.ConnectionString);
        settings.ClusterConfigurator = cb => cb.Subscribe<CommandStartedEvent>(e =>
        {
            if (e.Command.GetValue(e.CommandName, BsonNull.Value) != MongoConstants.OutgoingCollection) return;
            if (e.CommandName == "distinct") distincts.Enqueue(e.Command.ToJson());
            if (e.CommandName == "update" && competitorWinsEverything)
            {
                outgoing.UpdateMany(Builders<OutgoingMessage>.Filter.In(x => x.Id, ids),
                    Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, competitorNode));
            }
        });
        var store = new MongoDbMessageStore(new MongoClient(settings), AppFixture.DatabaseName, new WolverineOptions());

        await store.RecoverOrphanedOutgoingAsync(runtime, CancellationToken.None);

        // The one distinct left is the pass's read of the destinations.
        distincts.Count.ShouldBe(1, string.Join(Environment.NewLine, distincts));
        var owners = await outgoing.Find(Builders<OutgoingMessage>.Filter.In(x => x.Id, ids))
            .Project(x => x.OwnerId).ToListAsync(TestContext.Current.CancellationToken);
        owners.ShouldAllBe(x => x == (competitorWinsEverything ? competitorNode : runtime.DurabilitySettings.AssignedNodeNumber));

        // A unit that throws is logged, not rethrown, so the assertions above cannot show on their own that the pass finished.
        errors.ShouldBeEmpty();
    }
}
