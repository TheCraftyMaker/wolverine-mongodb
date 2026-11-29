using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Shouldly;
using Wolverine.MongoDB.Internals;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// A claim that disappears while a claim attempt is in flight (the TTL monitor, <c>DeleteExpiredAsync</c>, or a
/// <c>ReleaseAsync</c> from a rolled-back attempt) leaves no active claim, so the attempt must win. The command
/// subscriber deletes the stored claim from a second client just before the store sends its second command against
/// the deduplication collection, which is the point between a duplicate-key insert and a follow-up takeover.
/// </summary>
[Collection("mongodb")]
public class deduplication_claim_race
{
    private readonly AppFixture _fixture;

    public deduplication_claim_race(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task an_expired_claim_reaped_mid_attempt_is_still_claimed()
    {
        await _fixture.ClearAll();
        var id = "race-" + Guid.NewGuid();
        var claims = _fixture.Client.GetDatabase(AppFixture.DatabaseName)
            .GetCollection<BsonDocument>(MongoConstants.DeduplicationCollection);
        await claims.InsertOneAsync(
            new BsonDocument { { "_id", id }, { "expires", DateTime.UtcNow.AddHours(-1) } }, cancellationToken: Ct);

        var armed = false;
        var seen = 0;
        var settings = MongoClientSettings.FromConnectionString(_fixture.ConnectionString);
        settings.ClusterConfigurator = cb => cb.Subscribe<CommandStartedEvent>(e =>
        {
            if (!Volatile.Read(ref armed)) return;
            if (e.Command.GetValue(e.CommandName, BsonNull.Value) != MongoConstants.DeduplicationCollection) return;
            if (Interlocked.Increment(ref seen) == 2)
            {
                claims.DeleteOne(Builders<BsonDocument>.Filter.Eq("_id", id));
            }
        });

        var store = new MongoDbDeduplicationStore(new MongoClient(settings).GetDatabase(AppFixture.DatabaseName));
        Volatile.Write(ref armed, true);

        var claimed = await store.TryClaimAsync(id, DateTimeOffset.UtcNow.AddHours(1), Ct);

        claimed.ShouldBeTrue();
        (await claims.CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", id), cancellationToken: Ct))
            .ShouldBe(1);
    }
}
