using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Http;
using Wolverine.Http.Transport.Push;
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
    private const string Route = "/_wolverine/push/mongo-claims";

    private readonly AppFixture _fixture;
    public push_receiver_claim_release(AppFixture fixture) => _fixture = fixture;

    private async Task<WebApplication> buildAppAsync()
    {
        await _fixture.ClearAll();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MongoClaimedPushHandler));
            opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
            opts.UseMongoDbPersistence(AppFixture.DatabaseName);
            opts.OnException<MongoClaimedPushRequeueException>().Requeue();
        });
        builder.Services.AddWolverineHttp();

        var app = builder.Build();
        app.MapWolverinePushReceiver(Route, new MongoClaimedPushMapper(), o =>
        {
            o.AllowAnonymous();
            o.DeduplicateWithInbox = true;
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static HttpClient clientFor(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new HttpClient { BaseAddress = new Uri(address) };
    }

    private static async Task<HttpStatusCode> push(HttpClient client, Guid id, string name)
    {
        var body = new StringContent(JsonSerializer.Serialize(new MongoClaimedPush(name) { Id = id }), Encoding.UTF8,
            "application/json");
        var response = await client.PostAsync(Route, body, TestContext.Current.CancellationToken);
        return response.StatusCode;
    }

    [Fact]
    public async Task a_retry_releases_the_claim_so_the_redelivery_runs()
    {
        await using var app = await buildAppAsync();
        using var client = clientFor(app);
        var store = _fixture.BuildMessageStore();

        var id = Guid.NewGuid();
        (await push(client, id, "requeue")).ShouldBe(HttpStatusCode.InternalServerError);

        // The broker redelivers. The released claim must not read as handled, so the handler runs again
        (await push(client, id, "requeue")).ShouldBe(HttpStatusCode.InternalServerError);
        MongoClaimedPushHandler.RunsOf(id).ShouldBe(2);
        (await store.Admin.AllIncomingAsync()).ShouldNotContain(x => x.Id == id);
    }

    [Fact]
    public async Task a_handled_message_is_still_acked_as_a_duplicate()
    {
        await using var app = await buildAppAsync();
        using var client = clientFor(app);

        var id = Guid.NewGuid();
        (await push(client, id, "fast")).ShouldBe(HttpStatusCode.OK);
        (await push(client, id, "fast")).ShouldBe(HttpStatusCode.OK);

        MongoClaimedPushHandler.RunsOf(id).ShouldBe(1);
    }
}

public record MongoClaimedPush(string Name)
{
    public Guid Id { get; init; }
}

public class MongoClaimedPushRequeueException : Exception;

/// <summary>
/// Counts runs per message id in static state, so the hosts in this assembly that scan it conventionally can
/// compile the handler without a registered service.
/// </summary>
public static class MongoClaimedPushHandler
{
    private static readonly ConcurrentDictionary<Guid, int> Runs = new();

    public static int RunsOf(Guid id) => Runs.GetValueOrDefault(id);

    public static void Handle(MongoClaimedPush message)
    {
        Runs.AddOrUpdate(message.Id, 1, (_, runs) => runs + 1);

        if (message.Name == "requeue")
        {
            throw new MongoClaimedPushRequeueException();
        }
    }
}

/// <summary>
/// Reads the message straight out of the JSON body, with the broker's message id in it.
/// </summary>
public class MongoClaimedPushMapper : IPushEnvelopeMapper
{
    public async ValueTask<IReadOnlyList<Envelope>> MapAsync(HttpContext context, CancellationToken cancellation)
    {
        using var stream = new MemoryStream();
        await context.Request.Body.CopyToAsync(stream, cancellation);
        var data = stream.ToArray();

        var message = JsonSerializer.Deserialize<MongoClaimedPush>(data)!;

        return
        [
            new Envelope
            {
                Id = message.Id,
                Data = data,
                MessageType = typeof(MongoClaimedPush).ToMessageTypeName(),
                ContentType = "application/json"
            }
        ];
    }
}
