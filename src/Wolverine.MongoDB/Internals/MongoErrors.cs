using MongoDB.Driver;

namespace Wolverine.MongoDB.Internals;

/// <summary>
/// Classifies the failures the driver raises for a violated unique index. Each overload keeps the exact scope of
/// the exception type it takes; <see cref="IsDuplicateKeyFailure"/> is the tolerant form for writes inside a session.
/// </summary>
internal static class MongoErrors
{
    /// <summary>The server error code for a unique-index violation.</summary>
    internal const int DuplicateKeyErrorCode = 11000;

    /// <summary>True when a single-document write was rejected by a unique index, judged by error category.</summary>
    internal static bool IsDuplicateKey(MongoWriteException exception)
        => exception.WriteError?.Category == ServerErrorCategory.DuplicateKey;

    /// <summary>True when a command, such as findAndModify with an upsert, failed with the duplicate-key code.</summary>
    internal static bool IsDuplicateKey(MongoCommandException exception)
        => exception.Code == DuplicateKeyErrorCode;

    /// <summary>
    /// Recognises a duplicate-key failure across every shape the driver can surface for a failed
    /// insert inside a session, by category or by code 11000, walking inner exceptions.
    /// <para>
    /// Verified against MongoDB.Driver 3.10.0 / mongo:7: an in-transaction duplicate surfaces as
    /// <c>MongoBulkWriteException&lt;IncomingMessage&gt;</c> with a <em>single</em> write error
    /// (<c>code=11000</c>, <c>category=DuplicateKey</c>) at the index of the first offending
    /// document — the server fails fast, so later indexes are never attempted and the write-error
    /// list cannot be used to enumerate duplicates. That is why the dupe list comes from a
    /// post-abort probe instead. The remaining branches keep the classifier tolerant of other
    /// shapes rather than dependent on this one.
    /// </para>
    /// <para>
    /// Returns <c>false</c> when the exception carries <em>any</em> non-duplicate write error: a
    /// mixed failure must surface as itself so <c>DurableReceiver.cs:1614-1618</c> pauses the listener
    /// and runs the inbox-unavailable path instead of being reported as a duplicate.
    /// </para>
    /// </summary>
    internal static bool IsDuplicateKeyFailure(Exception exception)
    {
        switch (exception)
        {
            case MongoBulkWriteException bulk:
                if (bulk.WriteErrors.Any(w => !isDuplicateKey(w.Category, w.Code))) return false;
                return bulk.WriteErrors.Any(w => isDuplicateKey(w.Category, w.Code));

            case MongoWriteException write:
                return write.WriteError is { } error && isDuplicateKey(error.Category, error.Code);

            case MongoCommandException command:
                return IsDuplicateKey(command);

            case AggregateException aggregate:
                return aggregate.InnerExceptions.Any(IsDuplicateKeyFailure);

            default:
                return exception.InnerException is { } inner && IsDuplicateKeyFailure(inner);
        }
    }

    private static bool isDuplicateKey(ServerErrorCategory category, int code)
        => category == ServerErrorCategory.DuplicateKey || code == DuplicateKeyErrorCode;
}
