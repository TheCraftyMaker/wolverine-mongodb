using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace Wolverine.MongoDB.Tests;

#pragma warning disable CS8981

/// <summary>
/// Which sagas <c>MongoDbSagaStoreDiagnostics</c> answers for, and what a diagnostics call may do to the BSON
/// registry before the first saga message has run.
/// </summary>
[Collection("mongodb")]
public class saga_store_diagnostics_scope
{
    private readonly AppFixture _fixture;
    public saga_store_diagnostics_scope(AppFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<IHost> BuildHostAsync(Action<WolverineOptions> configure)
    {
        await _fixture.ClearAll();

        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
                opts.Services.AddSingleton<IMongoClient>(_fixture.Client);
                opts.UseMongoDbPersistence(AppFixture.DatabaseName);
                configure(opts);
            }).StartAsync(Ct);
    }

    /// <summary>
    /// A diagnostics read before the first saga message must not freeze a class map that disagrees with
    /// Wolverine's identity member. A frozen map with no id member makes every later saga message fail.
    /// </summary>
    [Fact]
    public async Task a_diagnostics_read_before_the_first_message_leaves_the_saga_usable()
    {
        using var host = await BuildHostAsync(opts =>
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DiagShipmentSaga)));

        var diagnostics = host.GetRuntime().SagaStorage;
        (await diagnostics.ReadSagaAsync(typeof(DiagShipmentSaga).FullName!, Guid.NewGuid(), Ct)).ShouldBeNull();

        var id = Guid.NewGuid();
        await host.InvokeMessageAndWaitAsync(new StartDiagShipment(id, "parcel"));

        var state = await diagnostics.ReadSagaAsync(typeof(DiagShipmentSaga).FullName!, id, Ct);
        state.ShouldNotBeNull();
        state.State.GetProperty("Note").GetString().ShouldBe("parcel");
    }

    /// <summary>
    /// In a mixed-persistence host, a saga whose chain another provider owns is not a MongoDB saga, even though
    /// the MongoDB provider's <c>CanPersist</c> claims every type.
    /// </summary>
    [Fact]
    public async Task a_saga_another_provider_owns_is_not_listed()
    {
        using var host = await BuildHostAsync(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(DiagSaga))
                .IncludeType(typeof(ForeignDiagSaga));
            opts.CodeGeneration.PersistenceProviders().Add(new ForeignSagaProvider(typeof(ForeignDiagSaga)));
        });

        var registered = await host.GetRuntime().SagaStorage.GetRegisteredSagasAsync(Ct);

        registered.Select(x => x.StateType.FullName).ShouldContain(typeof(DiagSaga).FullName);
        registered.Select(x => x.StateType.FullName).ShouldNotContain(typeof(ForeignDiagSaga).FullName);
        (await host.GetRuntime().SagaStorage.ListSagaInstancesAsync(typeof(ForeignDiagSaga).FullName!, 10, Ct))
            .ShouldBeEmpty();
    }

    /// <summary>
    /// Under <see cref="MultipleHandlerBehavior.Separated"/>, two saga types that start on the same message each get a
    /// saga chain under the parent chain's <c>ByEndpoint</c>, outside <c>HandlerGraph.Chains</c>. Both are MongoDB
    /// sagas, so diagnostics lists and reads both.
    /// </summary>
    [Fact]
    public async Task every_saga_of_a_separated_message_is_listed_and_readable()
    {
        using var host = await BuildHostAsync(opts =>
        {
            opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(SepAlphaSaga))
                .IncludeType(typeof(SepBetaSaga));
        });

        var diagnostics = host.GetRuntime().SagaStorage;
        var registered = (await diagnostics.GetRegisteredSagasAsync(Ct)).Select(x => x.StateType.FullName).ToList();
        registered.ShouldContain(typeof(SepAlphaSaga).FullName);
        registered.ShouldContain(typeof(SepBetaSaga).FullName);

        var id = Guid.NewGuid();
        await host.TrackActivity().IncludeExternalTransports().SendMessageAndWaitAsync(new StartSeparatedSagas(id));

        (await diagnostics.ReadSagaAsync(typeof(SepAlphaSaga).FullName!, id, Ct)).ShouldNotBeNull();
        (await diagnostics.ReadSagaAsync(typeof(SepBetaSaga).FullName!, id, Ct)).ShouldNotBeNull();
        (await diagnostics.ListSagaInstancesAsync(typeof(SepBetaSaga).FullName!, 10, Ct)).ShouldHaveSingleItem();
    }

    /// <summary>A selective provider that owns the chain of exactly one saga type.</summary>
    private sealed class ForeignSagaProvider : persistence_provider_precedence.SelectiveProvider, IPersistenceFrameProvider
    {
        private readonly Type _sagaType;
        public ForeignSagaProvider(Type sagaType) : base(sagaType) => _sagaType = sagaType;

        public new bool CanApply(IChain chain, IServiceContainer container)
            => chain is SagaChain saga && saga.SagaType == _sagaType;
    }
}

public record StartDiagShipment(Guid DiagShipmentId, string Note);

/// <summary>Keyed on <c>DiagShipmentId</c>, which Wolverine resolves and the driver's conventions do not.</summary>
public class DiagShipmentSaga : Wolverine.Saga
{
    public Guid DiagShipmentId { get; set; }
    public string Note { get; set; } = "";

    public void Start(StartDiagShipment cmd)
    {
        DiagShipmentId = cmd.DiagShipmentId;
        Note = cmd.Note;
    }
}

public record StartSeparatedSagas(Guid Id);

// Two saga types starting on one message need MultipleHandlerBehavior.Separated; [WolverineIgnore] keeps them out of
// conventional discovery in sibling suites, and IncludeType still registers them.
[WolverineIgnore]
public class SepAlphaSaga : Wolverine.Saga
{
    public Guid Id { get; set; }

    public void Start(StartSeparatedSagas cmd) => Id = cmd.Id;
}

[WolverineIgnore]
public class SepBetaSaga : Wolverine.Saga
{
    public Guid Id { get; set; }

    public void Start(StartSeparatedSagas cmd) => Id = cmd.Id;
}

public record StartForeignDiagSaga(string Id);

public class ForeignDiagSaga : Wolverine.Saga
{
    public string Id { get; set; } = "";

    public void Start(StartForeignDiagSaga cmd) => Id = cmd.Id;
}
