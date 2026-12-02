using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// One recovery unit that throws (an outbox destination, an inbox listener) must not stop the
/// other units or the steps that run after it in the same recovery tick (#359).
/// </summary>
[Collection("mongodb")]
public class recovery_isolation
{
    // Sorts before "local", so the distinct read of destinations returns it first.
    private static readonly Uri UnsendableDestination = new("aaa-unknown://queue/x");
    private static readonly Uri GoodDestination = new("local://recovery-isolation-out");
    private static readonly Uri PoisonListener = new("local://aaa-recovery-isolation-poison");
    private static readonly Uri GoodListener = new("local://recovery-isolation-in");

    private readonly AppFixture _fixture;
    public recovery_isolation(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task replay_runs_with_no_failing_unit()
    {
        var outcome = await runRecoveryAsync(withUnsendableOutboxRow: false, withUnreadableInboxRow: false);

        outcome.DeadLetters.ShouldBe(0);
    }

    [Fact]
    public async Task an_unsendable_outbox_row_does_not_stop_dead_letter_replay()
    {
        var outcome = await runRecoveryAsync(withUnsendableOutboxRow: true, withUnreadableInboxRow: false);

        outcome.DeadLetters.ShouldBe(0);
    }

    [Fact]
    public async Task an_unsendable_outbox_row_does_not_stop_recovery_of_another_destination()
    {
        var outcome = await runRecoveryAsync(withUnsendableOutboxRow: true, withUnreadableInboxRow: false);

        outcome.UnclaimedGoodOutgoing.ShouldBe(0);
    }

    [Fact]
    public async Task an_unreadable_inbox_row_does_not_stop_the_other_listener_the_outbox_or_replay()
    {
        var outcome = await runRecoveryAsync(withUnsendableOutboxRow: false, withUnreadableInboxRow: true);

        outcome.UnclaimedGoodIncoming.ShouldBe(0);
        outcome.UnclaimedGoodOutgoing.ShouldBe(0);
        outcome.DeadLetters.ShouldBe(0);
    }

    private sealed record Outcome(long DeadLetters, int UnclaimedGoodOutgoing, int UnclaimedGoodIncoming)
    {
        public bool Converged => DeadLetters == 0 && UnclaimedGoodOutgoing == 0 && UnclaimedGoodIncoming == 0;
    }

    private async Task<Outcome> runRecoveryAsync(bool withUnsendableOutboxRow, bool withUnreadableInboxRow)
    {
        var ct = TestContext.Current.CancellationToken;
        await _fixture.ClearAll();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = TimeSpan.Zero;
                opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(200);
                opts.Durability.DurabilityAgentEnabled = false;
                opts.Discovery.DisableConventionalDiscovery();
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
            }).StartAsync(ct);

        var store = _fixture.BuildMessageStore();

        var letter = ObjectMother.Envelope();
        letter.Destination = new Uri("local://recovery-isolation-replay");
        await store.Inbox.StoreIncomingAsync(letter);
        await store.Inbox.MoveToDeadLetterStorageAsync(letter, new InvalidOperationException("boom"));
        await store.DeadLetters.ReplayAsync(new DeadLetterEnvelopeQuery { MessageIds = [letter.Id] }, ct);

        var goodOutgoing = ObjectMother.Envelope();
        goodOutgoing.Destination = GoodDestination;
        goodOutgoing.DeliverBy = DateTimeOffset.UtcNow.AddMinutes(5);
        await store.Outbox.StoreOutgoingAsync(goodOutgoing, MongoConstants.AnyNode);

        var goodIncoming = ObjectMother.Envelope();
        goodIncoming.Destination = GoodListener;
        goodIncoming.Status = EnvelopeStatus.Incoming;
        goodIncoming.OwnerId = MongoConstants.AnyNode;
        await store.Inbox.StoreIncomingAsync(goodIncoming);

        if (withUnsendableOutboxRow)
        {
            var stray = ObjectMother.Envelope();
            stray.Destination = UnsendableDestination;
            await store.Outbox.StoreOutgoingAsync(stray, MongoConstants.AnyNode);
        }

        if (withUnreadableInboxRow)
        {
            // A body that does not deserialize: loading the page for this listener throws.
            var envelopeId = Guid.NewGuid();
            await _fixture.Client.GetDatabase(AppFixture.DatabaseName)
                .GetCollection<IncomingMessage>(MongoConstants.IncomingCollection)
                .InsertOneAsync(new IncomingMessage
                {
                    Id = envelopeId.ToString(),
                    EnvelopeId = envelopeId,
                    Status = EnvelopeStatus.Incoming,
                    OwnerId = MongoConstants.AnyNode,
                    Body = [0xFF, 0x00, 0x13],
                    MessageType = "poison",
                    ReceivedAt = PoisonListener.ToString()
                }, cancellationToken: ct);
        }

        var agent = new MongoDbDurabilityAgent(host.GetRuntime(), store);
        await agent.StartAsync(ct);
        Outcome outcome;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            outcome = await readOutcomeAsync(store, goodOutgoing.Id, ct);
            while (!outcome.Converged && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct);
                outcome = await readOutcomeAsync(store, goodOutgoing.Id, ct);
            }
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }

        return outcome;
    }

    private async Task<Outcome> readOutcomeAsync(MongoDbMessageStore store, Guid goodOutgoingId, CancellationToken ct)
    {
        var deadLetters = (await store.Admin.FetchCountsAsync()).DeadLetter;

        // Recovery claims a row for this node before it hands it on, so "still owned by any node" means "not recovered".
        var outgoing = await store.Admin.AllOutgoingAsync();
        var unclaimedOutgoing = outgoing.Count(x => x.Id == goodOutgoingId && x.OwnerId == MongoConstants.AnyNode);

        var unclaimedIncoming = (int)await _fixture.Client.GetDatabase(AppFixture.DatabaseName)
            .GetCollection<IncomingMessage>(MongoConstants.IncomingCollection)
            .CountDocumentsAsync(x => x.ReceivedAt == GoodListener.ToString()
                                      && x.OwnerId == MongoConstants.AnyNode
                                      && x.Status == EnvelopeStatus.Incoming, cancellationToken: ct);

        return new Outcome(deadLetters, unclaimedOutgoing, unclaimedIncoming);
    }
}
