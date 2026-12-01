using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;

namespace Wolverine.MongoDB.Tests;

/// <summary>
/// Releasing a claim (push receiver, durability pass, direct enqueue) deletes the inbox row. A row left
/// behind as Handled would make a redelivery of a message that no handler completed read as a duplicate.
/// </summary>
[Collection("mongodb")]
public class delete_incoming_envelope
{
    private readonly AppFixture _fixture;
    public delete_incoming_envelope(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task delete_incoming_envelope_removes_the_row()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();

        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("local://release-claim");
        envelope.Status = EnvelopeStatus.Incoming;
        await store.Inbox.StoreIncomingAsync(envelope);

        await store.Inbox.DeleteIncomingEnvelopeAsync(envelope);

        (await store.Inbox.IsHandledAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
        (await store.Inbox.ExistsAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task deleting_a_missing_row_is_a_no_op()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();

        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("local://release-claim-missing");

        await store.Inbox.DeleteIncomingEnvelopeAsync(envelope);

        (await store.Inbox.ExistsAsync(envelope, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }
}
