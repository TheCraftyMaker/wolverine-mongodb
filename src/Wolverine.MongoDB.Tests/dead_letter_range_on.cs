using MongoDB.Driver;
using JasperFx.Core;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability.DeadLetterManagement;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// <see cref="DeadLetterEnvelopeQuery.RangeOn"/> picks the timestamp that <c>Range</c> filters on. Query, discard and
/// replay share one filter builder, so each honours it the same way. A letter stored before <c>failedAt</c> existed
/// falls back to <c>sentAt</c>.
/// </summary>
[Collection("mongodb")]
public class dead_letter_range_on
{
    private readonly AppFixture _fixture;
    public dead_letter_range_on(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeadLetterEnvelopeQuery lastHour(DeadLetterTimeField on) => new()
    {
        Range = new TimeRange(DateTimeOffset.UtcNow.AddHours(-1), null),
        RangeOn = on
    };

    /// <summary>Sent two days ago, dead lettered now.</summary>
    private static async Task<Envelope> deadLetterSentTwoDaysAgoAsync(MongoDbMessageStore store)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("local://range-on");
        envelope.SentAt = DateTimeOffset.UtcNow.AddDays(-2);
        await store.Inbox.StoreIncomingAsync(envelope);
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new InvalidOperationException("boom"));
        return envelope;
    }

    [Fact]
    public async Task query_honours_RangeOn_FailedAt()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        await deadLetterSentTwoDaysAgoAsync(store);

        (await store.DeadLetters.QueryAsync(lastHour(DeadLetterTimeField.FailedAt), Ct)).TotalCount.ShouldBe(1);
        (await store.DeadLetters.QueryAsync(lastHour(DeadLetterTimeField.SentAt), Ct)).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task discard_honours_RangeOn_FailedAt()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        await deadLetterSentTwoDaysAgoAsync(store);

        await store.DeadLetters.DiscardAsync(lastHour(DeadLetterTimeField.SentAt), Ct);
        (await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(), Ct)).TotalCount.ShouldBe(1);

        await store.DeadLetters.DiscardAsync(lastHour(DeadLetterTimeField.FailedAt), Ct);
        (await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(), Ct)).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_letter_without_failedAt_falls_back_to_sentAt()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var envelope = await deadLetterSentTwoDaysAgoAsync(store);

        await _fixture.Client.GetDatabase(AppFixture.DatabaseName).GetCollection<DeadLetterMessage>("wolverine_dead_letters").UpdateManyAsync(
            Builders<DeadLetterMessage>.Filter.Empty, Builders<DeadLetterMessage>.Update.Unset("failedAt"),
            cancellationToken: Ct);

        (await store.DeadLetters.QueryAsync(lastHour(DeadLetterTimeField.FailedAt), Ct)).TotalCount.ShouldBe(0);

        var wide = new DeadLetterEnvelopeQuery
        {
            Range = new TimeRange(envelope.SentAt.AddMinutes(-1), envelope.SentAt.AddMinutes(1)),
            RangeOn = DeadLetterTimeField.FailedAt
        };
        (await store.DeadLetters.QueryAsync(wide, Ct)).TotalCount.ShouldBe(1);
    }
}
