using MongoDB.Driver;

namespace Wolverine.MongoDB.Internals;

public partial class MongoDbMessageStore
{
    private IMongoCollection<LockDocument> Locks { get; }
    private LockDocument? _leaderLock;

    private Guid NodeId => _options.UniqueNodeId;

    private async Task<bool> tryAttainAsync(string lockId, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var b = Builders<LockDocument>.Filter;
        var filter = b.And(b.Eq(x => x.Id, lockId),
            b.Or(b.Lt(x => x.ExpiresAt, now), b.Eq(x => x.NodeId, NodeId)));
        var update = Builders<LockDocument>.Update
            .Set(x => x.NodeId, NodeId)
            .Set(x => x.ExpiresAt, now.Add(_persistenceOptions.LockLeaseDuration));

        try
        {
            var doc = await Locks.FindOneAndUpdateAsync(filter, update,
                new FindOneAndUpdateOptions<LockDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.After }, token);
            if (lockId == MongoConstants.LeaderLockId)
            {
                _leaderLock = doc;
            }

            return true;
        }
        catch (Exception e) when (e is MongoCommandException command && MongoErrors.IsDuplicateKey(command)
                                  || e is MongoWriteException write && MongoErrors.IsDuplicateKey(write))
        {
            if (lockId == MongoConstants.LeaderLockId) _leaderLock = null;
            return false;
        }
    }

    private Task releaseLockAsync(string lockId)
        => Locks.DeleteOneAsync(Builders<LockDocument>.Filter.And(
            Builders<LockDocument>.Filter.Eq(x => x.Id, lockId),
            Builders<LockDocument>.Filter.Eq(x => x.NodeId, NodeId)));

    public bool HasLeadershipLock()
    {
        if (_leaderLock is null) return false;

        // Report leadership only while comfortably inside the lease (75%): a paused or
        // clock-skewed node must stop acting as leader BEFORE another node can take over.
        return _leaderLock.ExpiresAt - leaseMargin(_persistenceOptions.LockLeaseDuration) > DateTime.UtcNow;
    }

    /// <summary>
    /// True when a leader that renews the lease once per health check still reports leadership at the next check.
    /// The leader stops reporting leadership a quarter of the lease before it expires, so the lease must be
    /// longer than the check interval by that margin.
    /// </summary>
    internal static bool LeaseCoversHealthCheck(TimeSpan lease, TimeSpan healthCheckPollingTime)
        => lease - leaseMargin(lease) >= healthCheckPollingTime;

    private static TimeSpan leaseMargin(TimeSpan lease) => TimeSpan.FromTicks(lease.Ticks / 4);

    public Task<bool> TryAttainLeadershipLockAsync(CancellationToken token)
        => tryAttainAsync(MongoConstants.LeaderLockId, token);

    public async Task ReleaseLeadershipLockAsync()
    {
        try
        {
            await releaseLockAsync(MongoConstants.LeaderLockId);
        }
        finally
        {
            // Stepping down holds even when the delete fails: the lease document then expires on its own.
            _leaderLock = null;
        }
    }

    internal Task<bool> TryAttainScheduledJobLockAsync(CancellationToken token)
        => tryAttainAsync(MongoConstants.ScheduledLockId, token);

    internal Task ReleaseScheduledJobLockAsync() => releaseLockAsync(MongoConstants.ScheduledLockId);
}
