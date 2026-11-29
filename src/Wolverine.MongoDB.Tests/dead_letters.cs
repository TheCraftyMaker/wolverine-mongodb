using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability.DeadLetterManagement;

namespace Wolverine.MongoDB.Tests;

[Collection("mongodb")]
public class dead_letters
{
    private readonly AppFixture _fixture;
    public dead_letters(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task move_query_and_replay()
    {
        var store = _fixture.BuildMessageStore();
        await store.Admin.RebuildAsync();

        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("rabbitmq://queue/dl");
        await store.Inbox.StoreIncomingAsync(envelope);

        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new InvalidOperationException("boom"));

        var byId = await store.DeadLetters.DeadLetterEnvelopeByIdAsync(envelope.Id);
        byId.ShouldNotBeNull();

        var results = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(), CancellationToken.None);
        results.TotalCount.ShouldBe(1);

        await store.DeadLetters.ReplayAsync(
            new DeadLetterEnvelopeQuery { MessageIds = [envelope.Id] }, CancellationToken.None);
    }

    /// <summary>
    /// A page size of zero or less reads every match, on every page number, as the header-filtered path and the
    /// scheduled-message query do.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(-1, 1)]
    [InlineData(-1, 2)]
    public async Task a_page_size_of_zero_or_less_reads_every_match(int pageSize, int pageNumber)
    {
        var store = _fixture.BuildMessageStore();
        await store.Admin.RebuildAsync();

        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = new Uri("rabbitmq://queue/dl");
            await store.Inbox.StoreIncomingAsync(envelope);
            await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new InvalidOperationException("boom"));
        }

        var results = await store.DeadLetters.QueryAsync(
            new DeadLetterEnvelopeQuery { PageSize = pageSize, PageNumber = pageNumber }, CancellationToken.None);

        results.TotalCount.ShouldBe(3);
        results.Envelopes.Count.ShouldBe(3);
    }
}
