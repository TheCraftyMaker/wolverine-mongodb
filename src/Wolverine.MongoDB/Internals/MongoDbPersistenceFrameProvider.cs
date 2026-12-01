using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using MongoDB.Driver;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;

namespace Wolverine.MongoDB.Internals;

public class MongoDbPersistenceFrameProvider : IPersistenceFrameProvider
{
    // CanPersist below claims every entity type, which makes this a catch-all document store in
    // Wolverine's sense (Marten, RavenDb, Cosmos, Polecat all return true here). Core sorts catch-alls
    // AFTER selective providers such as EF Core (GenerationRulesExtensions.OrderedPersistenceProviders,
    // a stable OrderBy on this flag) so that in a mixed-persistence app an entity mapped by a selective
    // provider resolves to it regardless of which integration happened to register last. Every
    // integration registers with InsertFirstPersistenceStrategy, so without this flag whichever
    // UseXxx call came last sat at index 0 and won every entity — the GH-3443 failure mode.
    public bool IsCatchAll => true;

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container)
    {
        if (!chain.Middleware.OfType<TransactionalFrame>().Any())
        {
            // TransactionalFrame opens the session/transaction and wraps the chain in a
            // try/catch. It is marked IFlushesMessages so Wolverine does not append a
            // standalone FlushOutgoingMessages postprocessor; the commit postprocessor
            // commits the transaction and then flushes — committing AFTER the handler
            // writes and flushing AFTER the commit (avoiding flush-before-commit).
            chain.Middleware.Add(new TransactionalFrame());

            // On the start and saga-exists branches a saga chain commits and flushes through
            // CommitUnitOfWorkFrame, which SagaChain inlines right after the saga write. The
            // NotFound branch gets no such frame, so saga chains take a commit-only postprocessor:
            // it commits the NotFound branch and does nothing where the transaction is already
            // committed. It does not flush, because a second flush on the other branches would
            // trip MultiFlushMode.AssertOnMultiples; the pipeline flushes after the handler returns.
            chain.Postprocessors.Add(new CommitMongoTransactionFrame(flushOutgoing: chain is not SagaChain));
        }
    }

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container, Type entityType)
    {
        ApplyTransactionSupport(chain, container);
    }

    public bool CanApply(IChain chain, IServiceContainer container)
    {
        // Saga chains are persisted by this provider's saga frames. Without this, the saga
        // chain would not select this provider and the saga members below would never run.
        if (chain is SagaChain)
        {
            return true;
        }

        // Handlers that declare the session (or the unit-of-work helper, Task 9) as a
        // method parameter explicitly opt into the transaction.
        if (chain.HandlerCalls().Any(call => call.Method.GetParameters().Any(p =>
                p.ParameterType == typeof(IClientSessionHandle)
                || p.ParameterType == typeof(MongoDbUnitOfWork))))
        {
            return true;
        }

        var serviceDependencies = chain
            .ServiceDependencies(container, new[] { typeof(IMongoDatabase), typeof(IMongoClient) })
            .ToArray();

        return serviceDependencies.Any(x =>
            x == typeof(IMongoDatabase)
            || x == typeof(IMongoClient)
            || (x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IMongoCollection<>)));
    }

    public bool CanPersist(Type entityType, IServiceContainer container, out Type persistenceService)
    {
        persistenceService = typeof(IMongoDatabase);

        // Tier 1: DetermineStorageActionFrame + DetermineDeleteFrame(Variable,…) are now implemented,
        // so we advertise generic persistence like Cosmos (CosmosDbPersistenceFrameProvider:51-55) and
        // RavenDb (RavenDbPersistenceFrameProvider:56-60). The saga-vs-entity distinction is handled in
        // the frame factories below (branch on CanBeCastTo<Saga>()), NOT here. Unconditional true is
        // required for [Entity] loads, which select the provider via CanPersist(parameterType).
        return true;
    }

    // Resolve the saga's native identity-member type (Guid/int/long/string) via Wolverine's own
    // resolver — the same call the built-in lightweight provider uses
    // (LightweightSagaPersistenceFrameProvider.cs:80-82). No hand-rolled reflection.
    //
    // Delegates to MongoIdentityMapping.ResolveIdMember so identity resolution has exactly ONE code
    // path and one message across the provider and every saga/entity frame (the ArgumentException
    // type and message text are unchanged from before that consolidation).
    //
    // Scope: core only consults this on the envelope-header-only identity path
    // (SagaChain.cs:290-292, the SagaIdMember == null branch). Messages that carry a saga-id
    // member resolve the type from that member directly via PullSagaIdFromMessageFrame, so the
    // load/delete frames key _id off whatever typed sagaId variable they are handed regardless.
    // GetRawMemberType() is non-null by construction — see UpdateSagaFrame's constructor.
    public Type DetermineSagaIdType(Type sagaType, IServiceContainer container)
        => MongoIdentityMapping.ResolveIdMember(sagaType).GetRawMemberType()!;

    // Used for sagas AND [Entity] parameter loads (EntityAttribute.cs:165). Branch saga-vs-entity:
    // Saga subclasses keep the version-aware saga load; plain entities get the simple entity load.
    public Frame DetermineLoadFrame(IServiceContainer container, Type sagaType, Variable sagaId)
        => sagaType.CanBeCastTo<Saga>()
            ? new LoadSagaFrame(sagaType, sagaId)
            : new LoadEntityFrame(sagaType, sagaId);

    // Insert and update DIVERGE (S8 optimistic concurrency): insert is unguarded and stamps the
    // initial Saga.Version; update is version-guarded and throws SagaConcurrencyException on a
    // stale write. SagaChain emits insert only on the saga-does-not-exist branch and update only
    // on the saga-exists branch, so the two never collide. The completion DELETE is deliberately
    // left UNGUARDED by version (matches the lightweight SQL provider's DatabaseSagaSchema.cs) —
    // completion is terminal and a version throw there would only obstruct cleanup.
    public Frame DetermineInsertFrame(Variable saga, IServiceContainer container)
        => saga.VariableType.CanBeCastTo<Saga>()
            ? new InsertSagaFrame(saga)
            : new MongoUpsertEntityFrame(saga);

    public Frame CommitUnitOfWorkFrame(Variable saga, IServiceContainer container)
        => new CommitMongoTransactionFrame();

    public Frame DetermineUpdateFrame(Variable saga, IServiceContainer container)
        => saga.VariableType.CanBeCastTo<Saga>()
            ? new UpdateSagaFrame(saga)
            : new MongoUpsertEntityFrame(saga);

    public Frame DetermineDeleteFrame(Variable sagaId, Variable saga, IServiceContainer container)
        => new DeleteSagaFrame(sagaId, saga);

    // Update<T> return value (Update.cs:30). SagaChain calls DetermineUpdateFrame for a saga it loaded
    // itself; this entry point gets whatever a handler returned, with no version read to guard on.
    // A saga here came from a plain handler's Update<TSaga>, and the version-guarded update would
    // throw a SagaConcurrencyException for any saga not read at the same version, so it is refused.
    public Frame DetermineStorageUpdateFrame(Variable entity, IServiceContainer container)
    {
        if (entity.VariableType.CanBeCastTo<Saga>())
        {
            throw new InvalidOperationException(
                $"Cannot use Update<{entity.VariableType.FullNameInCode()}> from a non-saga handler: " +
                "saga types are managed by Wolverine saga chains, which own the saga's identity, " +
                "version guard, and collection. Change the saga from a saga handler instead.");
        }

        return new MongoUpsertEntityFrame(entity);
    }

    // Store<T> return value (Store.cs:26) is the only caller; SagaChain emits explicit
    // Insert/Update/Delete. A saga here came from a plain handler's Store<TSaga>. An upsert into the
    // saga collection would bypass the Saga.Version guard, and the guarded update never inserts, so it
    // is refused.
    public Frame DetermineStoreFrame(Variable saga, IServiceContainer container)
    {
        if (saga.VariableType.CanBeCastTo<Saga>())
        {
            throw new InvalidOperationException(
                $"Cannot use Store<{saga.VariableType.FullNameInCode()}> from a non-saga handler: " +
                "saga types are managed by Wolverine saga chains, which own the saga's identity, " +
                "version guard, and collection. Start and change the saga from a saga handler instead.");
        }

        return new MongoUpsertEntityFrame(saga);
    }

    // Generic single-variable delete (Delete<T> return value, Delete.cs:26). Entity-only — sagas reach
    // delete through the two-variable overload above via SagaChain. The handed variable IS the entity
    // (core's EntityVariable); the _id is class-map-extracted inside MongoEntityOperations.DeleteAsync.
    //
    // LD4: a saga arriving here came from a plain handler's Delete<TSaga> return value, and nothing
    // upstream guards it (Delete.cs:22-26 is gated only by CanPersist, which this provider hardcodes
    // true). Before this guard the delete silently targeted the un-prefixed ENTITY collection while
    // the saga lives in wolverine_saga_*, so it appeared to succeed and affected nothing. Routing it
    // to the saga frames instead was rejected: without a SagaChain there is no captured oldVersion,
    // which would trade a visible bug for silent OCC corruption inside the saga collection.
    public Frame DetermineDeleteFrame(Variable variable, IServiceContainer container)
    {
        if (variable.VariableType.CanBeCastTo<Saga>())
        {
            throw new InvalidOperationException(
                $"Cannot use Delete<{variable.VariableType.FullNameInCode()}> from a non-saga handler: " +
                "saga types are managed by Wolverine saga chains, which own the saga's identity, " +
                "version guard, and collection. Complete the saga from a saga handler with " +
                "MarkCompleted() instead.");
        }

        return new MongoDeleteEntityByVariableFrame(variable);
    }

    // Generic IStorageAction<T>/UnitOfWork<T> return value (IStorageAction.cs:27,:96). Entity-only.
    // Mirrors RavenDb/Cosmos's MethodCall-to-a-static-applier pattern: codegen auto-resolves
    // IMongoDatabase (0), IClientSessionHandle (1) and CancellationToken (3) from the chain's
    // variables; we set only Arguments[2] = action. The applier runs on the TransactionalFrame session
    // (ApplyTransactionSupport is invoked before this frame), so the entity write commits atomically
    // with the outbox.
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "MakeGenericMethod over the runtime entity type during Dynamic codegen; matches RavenDb/Cosmos providers. AOT consumers run pre-generated frames in TypeLoadMode.Static.")]
    public Frame DetermineStorageActionFrame(Type entityType, Variable action, IServiceContainer container)
    {
        // LD4 — same rejection as the single-variable DetermineDeleteFrame above, for the
        // IStorageAction<TSaga> form (IStorageAction.cs:23-27, Storage.cs:63-74, also gated only by
        // CanPersist). Guard first: nothing may be constructed for a saga on this path.
        if (entityType.CanBeCastTo<Saga>())
        {
            throw new InvalidOperationException(
                $"Cannot use IStorageAction<{entityType.FullNameInCode()}> from a non-saga handler: " +
                "saga types are managed by Wolverine saga chains, which own the saga's identity, " +
                "version guard, and collection. Return the saga from a saga handler, or complete it " +
                "with MarkCompleted(), instead.");
        }

        // No custom frame exists on this path (it builds a bare MethodCall), so the codegen-time
        // class-map alignment every entity frame constructor performs goes here instead.
        MongoIdentityMapping.EnsureIdMember(entityType);

        var method = typeof(MongoEntityOperations)
            .GetMethod(nameof(MongoEntityOperations.ApplyStorageActionAsync))!
            .MakeGenericMethod(entityType);

        var call = new MethodCall(typeof(MongoEntityOperations), method);
        call.Arguments[2] = action; // (IMongoDatabase, IClientSessionHandle, IStorageAction<T> action, CancellationToken)
        return call;
    }

    // Whole-collection reads for [All] / [FirstOrDefault] / [Queryable] (WolverineFx 6.38). Each type
    // has its own collection here (unlike Cosmos's single shared container, which is why Cosmos only
    // supports [Queryable]), so every one of the three is a plain read of that collection. The frames
    // resolve the outbox session non-forcingly, exactly like LoadEntityFrame: transaction-consistent
    // when the handler is transactional, session-less otherwise. A Saga subclass reads its
    // wolverine_saga_* collection; reads carry no version guard, so that is safe.
    public bool TryBuildAllFrame(Type entityType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame, [NotNullWhen(true)] out Variable? result)
    {
        var all = new MongoAllFrame(entityType);
        frame = all;
        result = all.Result;
        return true;
    }

    public bool TryBuildFirstOrDefaultFrame(Type entityType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame, [NotNullWhen(true)] out Variable? result)
    {
        var first = new MongoFirstOrDefaultFrame(entityType);
        frame = first;
        result = first.Result;
        return true;
    }

    public bool TryBuildQueryableFrame(Type elementType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame, [NotNullWhen(true)] out Variable? result)
    {
        var queryable = new MongoQueryableFrame(elementType);
        frame = queryable;
        result = queryable.Result;
        return true;
    }

    public Frame[] DetermineFrameToNullOutMaybeSoftDeleted(Variable entity)
    {
        return [];
    }
}
