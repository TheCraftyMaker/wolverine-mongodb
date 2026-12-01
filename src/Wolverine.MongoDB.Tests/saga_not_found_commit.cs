using System.Reflection;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// A saga's <c>NotFound</c> handler runs inside the handler transaction like every other branch of the
/// saga chain, so its session writes must be committed. Core emits the provider's
/// <c>CommitUnitOfWorkFrame</c> only on the start and saga-exists branches.
/// </summary>
[Collection("mongodb")]
public class saga_not_found_commit
{
    private readonly AppFixture _fixture;
    public saga_not_found_commit(AppFixture fixture) => _fixture = fixture;

    private IMongoCollection<NotFoundAudit> Audits =>
        _fixture.Client.GetDatabase(AppFixture.DatabaseName).GetCollection<NotFoundAudit>(NotFoundAudit.Collection);

    private async Task<IHost> buildHostAsync()
    {
        await _fixture.ClearAll();

        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(NotFoundAuditSaga));
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
                opts.Policies.AutoApplyTransactions();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static string generatedSourceFor(IHost host, Type messageType)
    {
        var graph = host.Services.GetRequiredService<HandlerGraph>();
        graph.HandlerFor(messageType);
        var chain = graph.ChainFor(messageType)!;
        var property = typeof(HandlerChain).GetProperty("SourceCode",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        return (string)property.GetValue(chain)!;
    }

    [Fact]
    public async Task a_session_write_in_a_not_found_handler_is_committed()
    {
        using var host = await buildHostAsync();
        var id = Guid.NewGuid();

        await host.InvokeMessageAndWaitAsync(new ContinueAuditedSaga(id));

        NotFoundAuditSaga.NotFoundRan.ShouldContain(id, "the NotFound handler never ran, so this proves nothing");
        var stored = await Audits.CountDocumentsAsync(Builders<NotFoundAudit>.Filter.Eq(x => x.Id, id),
            cancellationToken: TestContext.Current.CancellationToken);
        stored.ShouldBe(1, "the write the NotFound handler made through MongoDbUnitOfWork was not committed");
    }

    [Fact]
    public async Task the_not_found_branch_is_followed_by_a_commit_and_the_outbox_is_flushed_once()
    {
        using var host = await buildHostAsync();

        var code = generatedSourceFor(host, typeof(ContinueAuditedSaga));

        // Core emits `if (saga == null) { NotFound } else { handle, saga write, commit, flush }`. The
        // commit that covers the NotFound branch must follow the whole if/else, so it comes after the
        // saga-exists branch's flush.
        var notFound = code.IndexOf($".{nameof(NotFoundAuditSaga.NotFound)}(", StringComparison.Ordinal);
        var flush = code.IndexOf(".FlushOutgoingMessagesAsync(", StringComparison.Ordinal);
        var lastCommit = code.LastIndexOf(".CommitTransactionAsync(", StringComparison.Ordinal);
        var catchBlock = code.IndexOf("catch (System.Exception)", StringComparison.Ordinal);

        notFound.ShouldBeGreaterThan(-1, "the NotFound call was never emitted, so this proves nothing");
        flush.ShouldBeGreaterThan(notFound, "the saga-exists branch must commit and flush after the NotFound branch");
        lastCommit.ShouldBeGreaterThan(flush, "no commit follows the if/else, so the NotFound branch never commits");
        catchBlock.ShouldBeGreaterThan(lastCommit, "the commit must sit inside the transaction frame's try-block");

        // The commit after the if/else must not add a second flush, which MultiFlushMode.AssertOnMultiples
        // would reject on the branches that already flushed.
        code.Split(".FlushOutgoingMessagesAsync(").Length.ShouldBe(2);
    }
}

public record StartAuditedSaga(Guid Id);

public record ContinueAuditedSaga(Guid Id);

public class NotFoundAudit
{
    public const string Collection = "saga_not_found_audit";

    public Guid Id { get; set; }
}

[WolverineIgnore]
public class NotFoundAuditSaga : Saga
{
    public static readonly System.Collections.Concurrent.ConcurrentBag<Guid> NotFoundRan = [];

    public Guid Id { get; set; }

    public static NotFoundAuditSaga Start(StartAuditedSaga message) => new() { Id = message.Id };

    public void Handle(ContinueAuditedSaga message)
    {
    }

    public static async Task NotFound(ContinueAuditedSaga message, MongoDbUnitOfWork unitOfWork,
        CancellationToken cancellation)
    {
        await unitOfWork.Collection<NotFoundAudit>(NotFoundAudit.Collection)
            .InsertOneAsync(new NotFoundAudit { Id = message.Id }, cancellation);
        NotFoundRan.Add(message.Id);
    }
}
