using System.Collections.Concurrent;
using System.Text.Json;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Http.Transport.Push;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// A push receiver with <see cref="PushReceiverOptions.DeduplicateWithInbox"/> claims the message in the inbox
/// before it runs the handler. When the handler asks for a retry, the receiver releases the claim through
/// <c>IMessageInbox.DeleteIncomingEnvelopeAsync</c> so that the broker's redelivery can claim it again. This is
/// the MongoDB counterpart of upstream's <c>a_retry_releases_the_claim_so_the_redelivery_runs</c>
/// (<c>push_receiver_inbox_claim_5049.cs</c>).
/// </summary>
[Collection("mongodb")]
public class push_receiver_claim_release
{
    private static readonly Uri Address = new("http://localhost/_wolverine/push/mongo-claims");

    private readonly AppFixture _fixture;
    public push_receiver_claim_release(AppFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task a_retry_releases_the_claim_so_the_redelivery_runs()
    {
        await _fixture.ClearAll();
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MongoClaimedPushHandler));
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
                opts.OnException<MongoClaimedPushRetryException>().Requeue();
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var receiver = new PushReceiver(runtime, Address, deduplicateWithInbox: true);
        var id = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;

        // The first delivery fails and asks the broker to retry, which releases the claim.
        (await receiver.ReceiveAsync(pushed(id), ct)).ShouldBe(PushReceiveOutcome.Retry);
        (await runtime.Storage.Inbox.ExistsAsync(pushed(id), ct)).ShouldBeFalse();

        // The released claim must not read as handled, so the redelivery runs the handler, which now succeeds.
        (await receiver.ReceiveAsync(pushed(id), ct)).ShouldBe(PushReceiveOutcome.Acknowledged);
        MongoClaimedPushHandler.RunsOf(id).ShouldBe(2);

        // A redelivery after that is acked as a duplicate without running the handler again.
        (await receiver.ReceiveAsync(pushed(id), ct)).ShouldBe(PushReceiveOutcome.Duplicate);
        MongoClaimedPushHandler.RunsOf(id).ShouldBe(2);
    }

    private static Envelope pushed(Guid id) => new()
    {
        Id = id,
        Data = JsonSerializer.SerializeToUtf8Bytes(new MongoClaimedPush(id)),
        MessageType = typeof(MongoClaimedPush).ToMessageTypeName(),
        ContentType = "application/json"
    };
}

public record MongoClaimedPush(Guid Id);

public class MongoClaimedPushRetryException : Exception;

/// <summary>
/// Fails the first run of each message id and succeeds after that. The run count is static state: other hosts in
/// this assembly use conventional discovery and find this handler too, and they can compile it because it needs no
/// registered service.
/// </summary>
public static class MongoClaimedPushHandler
{
    private static readonly ConcurrentDictionary<Guid, int> Runs = new();

    public static int RunsOf(Guid id) => Runs.GetValueOrDefault(id);

    public static void Handle(MongoClaimedPush message)
    {
        if (Runs.AddOrUpdate(message.Id, 1, (_, runs) => runs + 1) == 1)
        {
            throw new MongoClaimedPushRetryException();
        }
    }
}
