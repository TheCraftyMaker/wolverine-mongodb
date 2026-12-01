using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using MongoDB.Driver;

namespace Wolverine.MongoDB.Internals;

/// <summary>
/// Base for the frames that write on the handler transaction's session: it resolves the session, the
/// database and the cancellation token the emitted call passes along. The session lookup forces the
/// transactional frame to open one, so a frame built on this base always runs inside the outbox transaction.
/// </summary>
internal abstract class MongoSessionFrame : AsyncFrame
{
    protected Variable Cancellation { get; private set; } = null!;
    protected Variable Database { get; private set; } = null!;
    protected Variable Session { get; private set; } = null!;

    public sealed override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        Session = chain.FindVariable(typeof(IClientSessionHandle));
        yield return Session;

        Database = chain.FindVariable(typeof(IMongoDatabase));
        yield return Database;

        Cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return Cancellation;
    }
}
