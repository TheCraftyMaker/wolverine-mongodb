using MongoDB.Driver;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// <c>DeleteIncomingEnvelopeAsync</c> removes the inbox document. A document left behind as Handled makes
/// <c>IsHandledAsync</c> report a message that no handler completed.
/// </summary>
[Collection("mongodb")]
public class delete_incoming_envelope
{
    private static readonly Uri DestinationOne = new("local://release-claim-one");
    private static readonly Uri DestinationTwo = new("local://release-claim-two");

    private readonly AppFixture _fixture;
    public delete_incoming_envelope(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task delete_incoming_envelope_removes_the_row()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();

        var envelope = incoming(DestinationOne);
        await store.Inbox.StoreIncomingAsync(envelope);

        var other = incoming(DestinationOne);
        await store.Inbox.StoreIncomingAsync(other);

        await store.Inbox.DeleteIncomingEnvelopeAsync(envelope);

        (await store.Inbox.IsHandledAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await store.Inbox.ExistsAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await readStatus(store, other)).ShouldBe(EnvelopeStatus.Incoming);
    }

    [Fact]
    public async Task a_released_claim_can_be_claimed_again()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();

        var envelope = incoming(DestinationOne);
        await store.Inbox.StoreIncomingAsync(envelope);

        await store.Inbox.DeleteIncomingEnvelopeAsync(envelope);

        // The push receiver's redelivery stores a new Incoming claim under the same identity.
        await Should.NotThrowAsync(() => store.Inbox.StoreIncomingAsync(envelope));
        (await readStatus(store, envelope)).ShouldBe(EnvelopeStatus.Incoming);
    }

    [Theory]
    [InlineData(EnvelopeStatus.Scheduled)]
    [InlineData(EnvelopeStatus.Handled)]
    public async Task a_row_is_deleted_whatever_its_status(EnvelopeStatus status)
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();

        var envelope = incoming(DestinationOne);
        envelope.Status = status;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        envelope.KeepUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        await store.Inbox.StoreIncomingAsync(envelope);
        (await readStatus(store, envelope)).ShouldBe(status);

        await store.Inbox.DeleteIncomingEnvelopeAsync(envelope);

        (await store.Inbox.ExistsAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task deleting_a_missing_row_is_a_no_op()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();

        await Should.NotThrowAsync(() => store.Inbox.DeleteIncomingEnvelopeAsync(incoming(DestinationOne)));
    }

    [Theory]
    [InlineData(MessageIdentity.IdOnly)]
    [InlineData(MessageIdentity.IdAndDestination)]
    public async Task an_envelope_with_only_id_and_destination_removes_the_row(MessageIdentity identity)
    {
        await _fixture.ClearAll();
        var store = buildStore(identity);

        var envelope = incoming(DestinationOne);
        await store.Inbox.StoreIncomingAsync(envelope);

        // The forwarded scheduled envelope path retires the parking row through a stand-in that carries
        // only the envelope id and the address the row was written under.
        await store.Inbox.DeleteIncomingEnvelopeAsync(new Envelope { Id = envelope.Id, Destination = DestinationOne });

        (await store.Inbox.ExistsAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task id_and_destination_keeps_the_row_of_the_other_destination()
    {
        await _fixture.ClearAll();
        var store = buildStore(MessageIdentity.IdAndDestination);

        var first = incoming(DestinationOne);
        await store.Inbox.StoreIncomingAsync(first);

        var second = incoming(DestinationTwo);
        second.Id = first.Id;
        await store.Inbox.StoreIncomingAsync(second);

        await store.Inbox.DeleteIncomingEnvelopeAsync(first);

        (await store.Inbox.ExistsAsync(first, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await readStatus(store, second)).ShouldBe(EnvelopeStatus.Incoming);
    }

    private static Envelope incoming(Uri destination)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = destination;
        envelope.Status = EnvelopeStatus.Incoming;
        return envelope;
    }

    private MongoDbMessageStore buildStore(MessageIdentity identity)
    {
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = identity;
        return new MongoDbMessageStore(_fixture.Client, AppFixture.DatabaseName, options);
    }

    private static async Task<EnvelopeStatus> readStatus(MongoDbMessageStore store, Envelope envelope)
    {
        var doc = await store.Incoming
            .Find(Builders<IncomingMessage>.Filter.Eq(x => x.Id, store.InboxIdentity(envelope)))
            .SingleAsync(TestContext.Current.CancellationToken);
        return doc.Status;
    }
}
