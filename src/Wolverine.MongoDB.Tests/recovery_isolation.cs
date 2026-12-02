using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// One recovery unit that throws (an outbox destination, an inbox listener, a whole step) must not stop the
/// other units or the steps that run after it in the same recovery tick.
/// </summary>
[Collection("mongodb")]
public class recovery_isolation
{
    // Sorts before "local", so the distinct read of destinations usually returns it first. The facts pass in either order.
    private static readonly Uri UnsendableDestination = new("aaa-unknown://queue/x");
    private static readonly Uri GoodDestination = new("local://recovery-isolation-out");
    private static readonly Uri PoisonListener = new("local://aaa-recovery-isolation-poison");
    private static readonly Uri GoodListener = new("local://recovery-isolation-in");

    private readonly AppFixture _fixture;
    public recovery_isolation(AppFixture fixture) => _fixture = fixture;

    private enum Fault
    {
        None,
        UnsendableOutboxRow,
        UnreadableInboxRow,

        // A receivedAt or destination that is not a string fails the distinct read, so the whole step throws.
        BrokenIncomingStep,
        BrokenOutgoingStep
    }

    [Fact]
    public async Task replay_runs_with_no_failing_unit()
    {
        var outcome = await runRecoveryAsync(Fault.None);

        outcome.DeadLetters.ShouldBe(0);
        outcome.UnclaimedGoodOutgoing.ShouldBe(0);
        outcome.UnclaimedGoodIncoming.ShouldBe(0);
        outcome.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_unsendable_outbox_row_does_not_stop_dead_letter_replay()
    {
        var expected = UnsendableDestination.ToString();
        var outcome = await runRecoveryAsync(Fault.UnsendableOutboxRow, expected);

        outcome.DeadLetters.ShouldBe(0);
        outcome.Errors.ShouldContain(x => x.Contains(expected));
    }

    [Fact]
    public async Task an_unsendable_outbox_row_does_not_stop_recovery_of_another_destination()
    {
        var expected = UnsendableDestination.ToString();
        var outcome = await runRecoveryAsync(Fault.UnsendableOutboxRow, expected);

        outcome.UnclaimedGoodOutgoing.ShouldBe(0);
        outcome.Errors.ShouldContain(x => x.Contains(expected));
        outcome.FaultRowGloballyOwned.ShouldBeTrue();
    }

    [Fact]
    public async Task an_unreadable_inbox_row_does_not_stop_the_other_listener_the_outbox_or_replay()
    {
        var expected = PoisonListener.ToString();
        var outcome = await runRecoveryAsync(Fault.UnreadableInboxRow, expected);

        outcome.UnclaimedGoodIncoming.ShouldBe(0);
        outcome.UnclaimedGoodOutgoing.ShouldBe(0);
        outcome.DeadLetters.ShouldBe(0);
        outcome.Errors.ShouldContain(x => x.Contains(expected));
        outcome.FaultRowGloballyOwned.ShouldBeTrue();
    }

    [Fact]
    public async Task a_failing_incoming_step_does_not_stop_the_outbox_or_replay()
    {
        const string expected = "Recovery step incoming recovery failed";
        var outcome = await runRecoveryAsync(Fault.BrokenIncomingStep, expected);

        outcome.UnclaimedGoodOutgoing.ShouldBe(0);
        outcome.DeadLetters.ShouldBe(0);
        outcome.Errors.ShouldContain(x => x.Contains(expected));
    }

    [Fact]
    public async Task a_failing_outgoing_step_does_not_stop_dead_letter_replay()
    {
        const string expected = "Recovery step outgoing recovery failed";
        var outcome = await runRecoveryAsync(Fault.BrokenOutgoingStep, expected);

        outcome.UnclaimedGoodIncoming.ShouldBe(0);
        outcome.DeadLetters.ShouldBe(0);
        outcome.Errors.ShouldContain(x => x.Contains(expected));
    }

    [Fact]
    public async Task a_tick_on_a_cancelled_token_runs_no_step_and_logs_no_error()
    {
        var ct = TestContext.Current.CancellationToken;
        await _fixture.ClearAll();
        var errors = new ConcurrentQueue<string>();
        using var host = await startHostAsync(errors, ct);

        var store = _fixture.BuildMessageStore();
        var goodOutgoing = await storeGoodOutgoingAsync(store);

        var agent = new MongoDbDurabilityAgent(host.GetRuntime(), store);

        await Should.ThrowAsync<OperationCanceledException>(() => agent.RecoverAsync(new CancellationToken(canceled: true)));

        var outcome = await readOutcomeAsync(store, goodOutgoing.Id, errors, ct);
        outcome.UnclaimedGoodOutgoing.ShouldBe(1);
        outcome.Errors.ShouldBeEmpty();
    }

    private sealed record Outcome(
        long DeadLetters,
        long UnclaimedGoodOutgoing,
        long UnclaimedGoodIncoming,
        IReadOnlyList<string> Errors)
    {
        public bool FaultRowGloballyOwned { get; init; }
    }

    private Task<IHost> startHostAsync(ConcurrentQueue<string> errors, CancellationToken ct)
        => Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.AddProvider(new ErrorCapture(errors, typeof(MongoDbMessageStore).Namespace!)))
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

    private static async Task<Envelope> storeGoodOutgoingAsync(MongoDbMessageStore store)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = GoodDestination;
        envelope.DeliverBy = DateTimeOffset.UtcNow.AddMinutes(5);
        await store.Outbox.StoreOutgoingAsync(envelope, MongoConstants.AnyNode);
        return envelope;
    }

    /// <summary>
    /// Runs the recovery loop until everything the fault leaves recoverable is recovered and the expected error text was
    /// logged, or 8 seconds pass.
    /// </summary>
    private async Task<Outcome> runRecoveryAsync(Fault fault, string? expectedError = null)
    {
        var ct = TestContext.Current.CancellationToken;
        await _fixture.ClearAll();

        var errors = new ConcurrentQueue<string>();
        using var host = await startHostAsync(errors, ct);

        var store = _fixture.BuildMessageStore();
        var database = _fixture.Client.GetDatabase(AppFixture.DatabaseName);

        var letter = ObjectMother.Envelope();
        letter.Destination = new Uri("local://recovery-isolation-replay");
        await store.Inbox.StoreIncomingAsync(letter);
        await store.Inbox.MoveToDeadLetterStorageAsync(letter, new InvalidOperationException("boom"));
        await store.DeadLetters.ReplayAsync(new DeadLetterEnvelopeQuery { MessageIds = [letter.Id] }, ct);

        var goodOutgoing = await storeGoodOutgoingAsync(store);

        var goodIncoming = ObjectMother.Envelope();
        goodIncoming.Destination = GoodListener;
        goodIncoming.Status = EnvelopeStatus.Incoming;
        goodIncoming.OwnerId = MongoConstants.AnyNode;
        await store.Inbox.StoreIncomingAsync(goodIncoming);

        Func<Task<bool>> faultRowGloballyOwned = () => Task.FromResult(false);

        switch (fault)
        {
            case Fault.UnsendableOutboxRow:
                var stray = ObjectMother.Envelope();
                stray.Destination = UnsendableDestination;
                await store.Outbox.StoreOutgoingAsync(stray, MongoConstants.AnyNode);
                faultRowGloballyOwned = async () => await store.Outgoing.CountDocumentsAsync(
                    x => x.Id == stray.Id && x.OwnerId == MongoConstants.AnyNode, cancellationToken: ct) == 1;
                break;

            case Fault.UnreadableInboxRow:
                // A body that does not deserialize: loading the page for this listener throws.
                var envelopeId = Guid.NewGuid();
                var poisonId = envelopeId.ToString();
                await store.Incoming.InsertOneAsync(new IncomingMessage
                {
                    Id = poisonId,
                    EnvelopeId = envelopeId,
                    Status = EnvelopeStatus.Incoming,
                    OwnerId = MongoConstants.AnyNode,
                    Body = [0xFF, 0x00, 0x13],
                    MessageType = "poison",
                    ReceivedAt = PoisonListener.ToString()
                }, cancellationToken: ct);
                faultRowGloballyOwned = async () => await store.Incoming.CountDocumentsAsync(
                    x => x.Id == poisonId && x.OwnerId == MongoConstants.AnyNode, cancellationToken: ct) == 1;
                break;

            case Fault.BrokenIncomingStep:
                await database.GetCollection<BsonDocument>(MongoConstants.IncomingCollection).InsertOneAsync(new BsonDocument
                {
                    ["_id"] = "broken-incoming-step",
                    ["status"] = nameof(EnvelopeStatus.Incoming),
                    ["ownerId"] = MongoConstants.AnyNode,
                    ["receivedAt"] = 42
                }, cancellationToken: ct);
                break;

            case Fault.BrokenOutgoingStep:
                await database.GetCollection<BsonDocument>(MongoConstants.OutgoingCollection).InsertOneAsync(new BsonDocument
                {
                    ["ownerId"] = MongoConstants.AnyNode,
                    ["destination"] = 42
                }, cancellationToken: ct);
                break;
        }

        bool done(Outcome outcome)
            => outcome.DeadLetters == 0
               && (fault == Fault.BrokenOutgoingStep || outcome.UnclaimedGoodOutgoing == 0)
               && (fault == Fault.BrokenIncomingStep || outcome.UnclaimedGoodIncoming == 0)
               && (expectedError is null || outcome.Errors.Any(x => x.Contains(expectedError)));

        var agent = new MongoDbDurabilityAgent(host.GetRuntime(), store);
        await agent.StartAsync(ct);
        Outcome outcome;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            outcome = await readOutcomeAsync(store, goodOutgoing.Id, errors, ct);
            while (!done(outcome) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct);
                outcome = await readOutcomeAsync(store, goodOutgoing.Id, errors, ct);
            }
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }

        return outcome with { FaultRowGloballyOwned = await faultRowGloballyOwned() };
    }

    private static async Task<Outcome> readOutcomeAsync(MongoDbMessageStore store, Guid goodOutgoingId,
        ConcurrentQueue<string> errors, CancellationToken ct)
    {
        var deadLetters = (await store.Admin.FetchCountsAsync()).DeadLetter;

        // Recovery claims a row for this node before it hands it on, so "still owned by any node" means "not recovered".
        var unclaimedOutgoing = await store.Outgoing.CountDocumentsAsync(
            x => x.Id == goodOutgoingId && x.OwnerId == MongoConstants.AnyNode, cancellationToken: ct);

        var unclaimedIncoming = await store.Incoming.CountDocumentsAsync(x => x.ReceivedAt == GoodListener.ToString()
                                                                              && x.OwnerId == MongoConstants.AnyNode
                                                                              && x.Status == EnvelopeStatus.Incoming,
            cancellationToken: ct);

        return new Outcome(deadLetters, unclaimedOutgoing, unclaimedIncoming, errors.ToArray());
    }
}
