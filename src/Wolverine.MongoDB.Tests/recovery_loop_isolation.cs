using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.MongoDB.Internals;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// One recovery step, destination or listener that throws on every tick must not stop the steps after it.
/// </summary>
[Collection("mongodb")]
public class recovery_loop_isolation
{
    private readonly AppFixture _fixture;
    public recovery_loop_isolation(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<int> deadLettersLeftAfterRecoveryTicks(bool withUnsendableOutboxRow)
    {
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
            }).StartAsync(Ct);
        var store = _fixture.BuildMessageStore();
        var agent = new MongoDbDurabilityAgent(host.Services.GetRequiredService<IWolverineRuntime>(), store);

        var letter = ObjectMother.Envelope();
        letter.Destination = new Uri("local://replay");
        await store.Inbox.StoreIncomingAsync(letter);
        await store.Inbox.MoveToDeadLetterStorageAsync(letter, new InvalidOperationException("boom"));
        await store.DeadLetters.ReplayAsync(new DeadLetterEnvelopeQuery { MessageIds = [letter.Id] }, Ct);

        if (withUnsendableOutboxRow)
        {
            var stray = ObjectMother.Envelope();
            stray.Destination = new Uri("nosuchtransport://queue/x");
            await store.Outbox.StoreOutgoingAsync(stray, 0);
        }

        await agent.StartAsync(Ct);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline && (await store.Admin.FetchCountsAsync()).DeadLetter != 0)
            {
                await Task.Delay(100, Ct);
            }
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
        }

        return (await store.Admin.FetchCountsAsync()).DeadLetter;
    }

    [Fact]
    public async Task control_replayable_dead_letter_is_replayed()
        => (await deadLettersLeftAfterRecoveryTicks(false)).ShouldBe(0);

    [Fact]
    public async Task one_unsendable_outbox_row_must_not_stop_dead_letter_replay()
        => (await deadLettersLeftAfterRecoveryTicks(true)).ShouldBe(0);
}
