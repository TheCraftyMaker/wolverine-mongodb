using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using MongoDB.Driver;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.MongoDB.Internals;

/// <summary>
/// Opens a MongoDB session + transaction, enlists the MessageContext in the
/// Wolverine outbox, and wraps the rest of the handler chain in a try/catch so
/// that any failure aborts the transaction. Implements <see cref="IFlushesMessages"/>
/// so Wolverine does NOT append a standalone <see cref="FlushOutgoingMessages"/>
/// postprocessor: flushing happens AFTER the commit in <see cref="CommitMongoTransactionFrame"/>
/// to avoid the flush-before-commit stranding bug.
/// </summary>
internal class TransactionalFrame : AsyncFrame, IFlushesMessages
{
    private Variable? _cancellation;
    private Variable? _client;
    private Variable? _context;
    private Variable? _database;

    public TransactionalFrame()
    {
        // The MongoDB session this frame opens. Downstream frames (the commit
        // postprocessor) discover it through this created variable.
        Session = new Variable(typeof(IClientSessionHandle), "mongoSession", this);

        // The session-bound unit of work, constructed from the open session +
        // database. Handlers that take a MongoDbUnitOfWork parameter resolve it here.
        UnitOfWork = new Variable(typeof(MongoDbUnitOfWork), "mongoUnitOfWork", this);
    }

    public Variable Session { get; }

    public Variable UnitOfWork { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        // IMongoClient is registered by UseMongoDbPersistence
        _client = chain.FindVariable(typeof(IMongoClient));
        yield return _client;

        // IMongoDatabase is registered by UseMongoDbPersistence; the unit of work is
        // built from it together with the session this frame opens.
        _database = chain.FindVariable(typeof(IMongoDatabase));
        yield return _database;

        _context = chain.TryFindVariable(typeof(IMessageContext), VariableSource.NotServices);

        if (_context != null)
        {
            yield return _context;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.BlankLine();
        writer.WriteComment("Open a MongoDB session and transaction for the outbox unit of work");
        writer.Write(
            $"using var {Session.Usage} = await {_client!.Usage}.{nameof(IMongoClient.StartSessionAsync)}(cancellationToken: {_cancellation!.Usage}).ConfigureAwait(false);");
        // The options are NOT optional: MongoDB discards the store's handle-level write and
        // read concern for in-transaction operations, so an option-less StartTransaction()
        // would commit at the consumer's MongoClient default. See MongoTransactionOptions.
        writer.Write(
            $"{Session.Usage}.{nameof(IClientSessionHandle.StartTransaction)}({typeof(MongoTransactionOptions).FullNameInCode()}.{nameof(MongoTransactionOptions.Durable)});");

        writer.WriteComment("Session-bound unit of work for handlers that take MongoDbUnitOfWork");
        writer.Write(
            $"var {UnitOfWork.Usage} = new {typeof(MongoDbUnitOfWork).FullNameInCode()}({Session.Usage}, {_database!.Usage});");

        if (_context != null)
        {
            writer.WriteComment("Enlist in the MongoDB outbox transaction");
            writer.Write(
                $"var mongoEnvelopeTransaction = new {typeof(MongoDbEnvelopeTransaction).FullNameInCode()}({Session.Usage}, {_context.Usage});");
            writer.Write(
                $"{_context.Usage}.{nameof(MessageContext.EnlistInOutbox)}(mongoEnvelopeTransaction);");

            // Wrap the remainder of the chain (including the commit postprocessor that is
            // part of Next) so that any exception aborts the transaction and rethrows.
            writer.Write("BLOCK:try");
            Next?.GenerateCode(method, writer);
            writer.FinishBlock();
            writer.Write($"BLOCK:catch ({typeof(Exception).FullNameInCode()})");
            writer.Write("await mongoEnvelopeTransaction.RollbackAsync().ConfigureAwait(false);");
            writer.Write("throw;");
            writer.FinishBlock();
        }
        else
        {
            Next?.GenerateCode(method, writer);
        }
    }
}

/// <summary>
/// Commits the MongoDB outbox transaction and then flushes the MessageContext's
/// outgoing messages. Emitted as a postprocessor (part of <see cref="TransactionalFrame"/>'s
/// try-block via Next) so the commit happens before the outgoing messages are relayed
/// to the broker — committing AFTER the handler writes and flushing AFTER the commit.
/// The commit is guarded by <c>IsInTransaction</c>, so a second commit frame on a path that
/// already committed does nothing.
/// </summary>
internal class CommitMongoTransactionFrame : AsyncFrame
{
    private readonly bool _flushOutgoing;
    private Variable? _cancellation;
    private Variable? _session;
    private Variable? _context;

    /// <param name="flushOutgoing">
    /// <c>false</c> emits the commit alone. The outgoing messages are then flushed by the
    /// pipeline after the handler returns, which is still after the commit.
    /// </param>
    public CommitMongoTransactionFrame(bool flushOutgoing = true)
    {
        _flushOutgoing = flushOutgoing;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IClientSessionHandle));
        yield return _session;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        if (!_flushOutgoing)
        {
            yield break;
        }

        _context = chain.TryFindVariable(typeof(IMessageContext), VariableSource.NotServices);
        if (_context != null)
        {
            yield return _context;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.BlankLine();
        writer.WriteComment(_flushOutgoing
            ? "Commit the MongoDB outbox transaction, then flush outgoing messages"
            : "Commit the MongoDB outbox transaction if no earlier frame on this path committed it");
        writer.Write($"BLOCK:if ({_session!.Usage}.IsInTransaction)");
        writer.Write(
            $"await {_session.Usage}.{nameof(IClientSessionHandle.CommitTransactionAsync)}({_cancellation!.Usage}).ConfigureAwait(false);");
        writer.FinishBlock();

        if (_context != null)
        {
            writer.Write(
                $"await {_context.Usage}.{nameof(MessageContext.FlushOutgoingMessagesAsync)}().ConfigureAwait(false);");
        }

        Next?.GenerateCode(method, writer);
    }
}
