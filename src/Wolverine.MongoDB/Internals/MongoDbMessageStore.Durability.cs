using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;

namespace Wolverine.MongoDB.Internals;

/// <summary>The live node numbers as the Main store reports them, and the highest number ever observed.</summary>
internal readonly record struct ActiveNodes(IReadOnlyList<int> Numbers, int HighWaterMark);

public partial class MongoDbMessageStore
{
    /// <summary>
    /// Moves dead-letter documents that have been flagged <c>Replayable</c> back into
    /// <c>wolverine_incoming_envelopes</c> as globally-owned Incoming envelopes, then removes
    /// them from the dead-letter queue. Mirrors the RDBMS
    /// <c>MoveReplayableErrorMessagesToIncomingOperation</c>; called from the durability agent's
    /// recovery loop so flagging a dead letter replayable actually re-delivers it.
    /// </summary>
    internal async Task ReplayDeadLettersAsync(CancellationToken token, ILogger? logger = null)
    {
        async Task unflagAsync(DeadLetterMessage doc) =>
            await DeadLetterDocs.UpdateOneAsync(
                Builders<DeadLetterMessage>.Filter.Eq(x => x.Id, doc.Id),
                Builders<DeadLetterMessage>.Update.Set(x => x.Replayable, false),
                cancellationToken: token);

        var replayable = await DeadLetterDocs
            .Find(Builders<DeadLetterMessage>.Filter.Eq(x => x.Replayable, true))
            .Limit(_options.Durability.RecoveryBatchSize)
            .ToListAsync(token);

        var toReplay = new List<(DeadLetterMessage Doc, Envelope Envelope)>();

        foreach (var doc in replayable)
        {
            if (doc.Body is not { Length: > 0 })
            {
                // A poison dead letter without a serialized body cannot be replayed.
                // Unflag it (instead of failing every tick) and leave it queryable.
                await unflagAsync(doc);
                continue;
            }

            Envelope envelope;
            try
            {
                envelope = EnvelopeSerializer.Deserialize(doc.Body);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // A damaged body fails the same way on every tick and would stop every other letter.
                logger?.LogError(e, "Dead letter {Id} has a body that does not deserialize and is no longer replayable", doc.Id);
                await unflagAsync(doc);
                continue;
            }

            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = MongoConstants.AnyNode;
            toReplay.Add((doc, envelope));
        }

        if (toReplay.Count == 0)
        {
            return;
        }

        try
        {
            // Batch store is all-or-nothing: the common case (no duplicates in the batch)
            // persists every envelope and deletes every handled DLQ doc in two round trips
            // instead of one StoreIncomingAsync + DeleteOneAsync pair per letter.
            await StoreIncomingAsync(toReplay.Select(x => x.Envelope).ToList());
            await DeadLetterDocs.DeleteManyAsync(
                Builders<DeadLetterMessage>.Filter.In(x => x.Id, toReplay.Select(x => x.Doc.Id)), token);
        }
        catch (DuplicateIncomingEnvelopeException)
        {
            // The batch persisted nothing: at least one envelope in it already exists in the
            // inbox (the crash-window shape below). Fall back to the per-letter path so every
            // OTHER letter in the batch still replays, and the documented idempotent-replay
            // behavior (a duplicate converges by deleting its DLQ doc) survives.
            foreach (var (doc, envelope) in toReplay)
            {
                try
                {
                    await StoreIncomingAsync(envelope);
                }
                catch (DuplicateIncomingEnvelopeException)
                {
                    // A previous pass (or a competing node) already re-inserted this envelope
                    // and crashed before deleting the DLQ doc. Fall through: removing the
                    // DLQ doc below is what converges the replay.
                }

                await DeadLetterDocs.DeleteOneAsync(
                    Builders<DeadLetterMessage>.Filter.Eq(x => x.Id, doc.Id), token);
            }
        }
    }

    /// <summary>
    /// Translation of the Cosmos durability agent's runScheduledJobs body: find scheduled
    /// envelopes that are due, flip them to Incoming owned by this node, and enqueue them
    /// to the local scheduled queue for immediate execution.
    /// </summary>
    internal async Task PublishDueScheduledMessagesAsync(IWolverineRuntime runtime, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var b = Builders<IncomingMessage>.Filter;
        var filter = b.And(
            b.Eq(x => x.Status, EnvelopeStatus.Scheduled),
            b.Lte(x => x.ExecutionTime, now));

        var due = await Incoming.Find(filter)
            .Sort(Builders<IncomingMessage>.Sort.Ascending(x => x.ExecutionTime))
            .Limit(runtime.DurabilitySettings.RecoveryBatchSize)
            .ToListAsync(token);

        if (due.Count == 0)
        {
            return;
        }

        var localQueue = (ILocalQueue)runtime.Endpoints.AgentForLocalQueue(TransportConstants.Scheduled);
        var ownerId = runtime.DurabilitySettings.AssignedNodeNumber;

        foreach (var message in due)
        {
            // Claim each selected document atomically, re-asserting the SELECT predicate against
            // the same `now`. A refused claim is simply skipped and re-selected on a later tick.
            // A crash after the flip but before enqueue leaves the doc Incoming owned by this
            // node's number. Orphan recovery only matches OwnerId == AnyNode, so the doc is not
            // re-picked while owned. Solo mode releases all ownership at the next startup
            // (NodeAgentController.StartLocally); Balanced mode releases it through
            // ReleaseDeadNodeOwnershipAsync once this node's number is confirmed dead.
            var claimed = await TryClaimDueScheduledMessageAsync(message.Id, ownerId, now, token);

            if (claimed is null)
            {
                continue;
            }

            var envelope = claimed.Read();
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = ownerId;
            await localQueue.EnqueueAsync(envelope);
        }
    }

    /// <summary>
    /// Atomically claims ONE due scheduled document: flips Scheduled -&gt; Incoming owned by
    /// <paramref name="ownerId" />, but only while the document is <em>still</em> Scheduled AND
    /// <em>still</em> due as of <paramref name="now" />. Returns the post-update document, or
    /// <c>null</c> when the claim was refused.
    /// <para>
    /// Both conjuncts are load-bearing, and they guarantee DIFFERENT properties:
    /// </para>
    /// <para>
    /// <c>Status == Scheduled</c> gives exactly-once across competing nodes — <c>findAndModify</c>
    /// is atomic per document, so only one claimer flips it. It also absorbs a concurrent
    /// <c>IScheduledMessages.CancelAsync</c>, which DELETES the document
    /// (<c>MongoDbMessageStore.ScheduledMessages.cs</c>), leaving nothing to match.
    /// </para>
    /// <para>
    /// <c>ExecutionTime &lt;= now</c> is NOT redundant with the caller's select, even though the
    /// select asserted the same thing on the same <paramref name="now" />. It exists because
    /// <c>IScheduledMessages.RescheduleAsync</c> writes only <c>ExecutionTime</c> and deliberately
    /// leaves <c>Status == Scheduled</c>: a reschedule committing between the batch select and
    /// this document's claim would otherwise still satisfy the status guard, and the message would
    /// be enqueued for immediate execution while carrying its new future time. Do not delete this
    /// conjunct, and if the per-document loop is ever collapsed into a set-based
    /// <c>UpdateMany</c>, carry it into the batch filter.
    /// </para>
    /// <para>
    /// <paramref name="now" /> must be the instant the select captured, never a fresh
    /// <c>DateTimeOffset.UtcNow</c>: the same value through the same member serializer truncates
    /// identically to <c>ExecutionTime</c>'s millisecond-precision BSON Date, so the claim is an
    /// exact re-assertion of the select predicate with no boundary edge case.
    /// </para>
    /// </summary>
    internal async Task<IncomingMessage?> TryClaimDueScheduledMessageAsync(
        string id, int ownerId, DateTimeOffset now, CancellationToken token)
    {
        var b = Builders<IncomingMessage>.Filter;
        return await Incoming.FindOneAndUpdateAsync(
            b.And(
                b.Eq(x => x.Id, id),
                b.Eq(x => x.Status, EnvelopeStatus.Scheduled),
                b.Lte(x => x.ExecutionTime, now)),
            Builders<IncomingMessage>.Update
                .Set(x => x.Status, EnvelopeStatus.Incoming)
                .Set(x => x.OwnerId, ownerId),
            new FindOneAndUpdateOptions<IncomingMessage> { ReturnDocument = ReturnDocument.After },
            token);
    }

    /// <summary>
    /// Best-effort orphan recovery: reassign globally-owned incoming envelopes to listeners
    /// that are currently accepting. Mirrors the Cosmos durability agent's incoming recovery.
    /// </summary>
    internal async Task RecoverOrphanedIncomingAsync(IWolverineRuntime runtime, CancellationToken token)
    {
        var b = Builders<IncomingMessage>.Filter;
        var filter = b.And(
            b.Eq(x => x.OwnerId, MongoConstants.AnyNode),
            b.Eq(x => x.Status, EnvelopeStatus.Incoming),
            b.Ne(x => x.ReceivedAt, null));

        var listeners = await Incoming.Distinct(x => x.ReceivedAt, filter, cancellationToken: token).ToListAsync(token);

        foreach (var listenerStr in listeners)
        {
            if (listenerStr is null)
            {
                continue;
            }

            try
            {
                await recoverIncomingForListenerAsync(runtime, new Uri(listenerStr), token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // One listener that cannot be recovered must not stop recovery for the others.
                runtime.LoggerFactory.CreateLogger<MongoDbMessageStore>()
                    .LogError(e, "Error trying to recover incoming envelopes for {Listener}", listenerStr);
            }
        }
    }

    private async Task recoverIncomingForListenerAsync(IWolverineRuntime runtime, Uri listener, CancellationToken token)
    {
        // The agent runs per database, so it may sit on a node that does not execute this address: a single node
        // listener or a global partition's companion queue recovers through the listener that owns it.
        if (runtime.Endpoints.ListenerOwnsItsInboxRecovery(listener))
        {
            return;
        }

        var circuit = runtime.Endpoints.FindListenerCircuit(listener);
        if (circuit is null || circuit.Status != ListeningStatus.Accepting)
        {
            return;
        }

        var nodeNumber = runtime.DurabilitySettings.AssignedNodeNumber;
        var envelopes = await LoadPageOfGloballyOwnedIncomingAsync(listener, runtime.DurabilitySettings.RecoveryBatchSize);
        // TryClaimIncomingAsync returns only the rows this node won. Each claim re-asserts Status == Incoming, so a row
        // rescheduled for retry since the page was read is left alone instead of running before its delay.
        var claimed = await TryClaimIncomingAsync(nodeNumber, envelopes);

        // One envelope at a time: a failure or a stop part way through must release only the rows the listener never
        // took. Releasing a row it already took would let another node run it a second time.
        for (var i = 0; i < claimed.Count; i++)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await circuit.EnqueueDirectlyAsync([claimed[i]]);
            }
            catch
            {
                // This node owns these rows now, and no recovery path releases a row that a live node owns.
                await releaseUnacceptedIncomingAsync(runtime, listener, claimed.Skip(i).ToList());
                throw;
            }
        }
    }

    private async Task releaseUnacceptedIncomingAsync(IWolverineRuntime runtime, Uri listener,
        IReadOnlyList<Envelope> envelopes)
    {
        try
        {
            await ReassignIncomingAsync(MongoConstants.AnyNode, envelopes);
        }
        catch (Exception e)
        {
            runtime.LoggerFactory.CreateLogger<MongoDbMessageStore>().LogError(e,
                "Error trying to release {Count} un-enqueued incoming envelopes for {Listener} back to any node",
                envelopes.Count, listener);
        }
    }

    /// <summary>
    /// Node numbers observed as owned-but-unregistered on the previous orphan sweep. Per-store
    /// state, not per-agent: <c>StartScheduledJobs</c> and <c>BuildAgent</c> each construct a new
    /// <c>MongoDbDurabilityAgent</c>, so "one agent per store" is not guaranteed by construction,
    /// while one dead-set per database is. Today the orphan-sweep loop is the only live caller (the
    /// scheduled-jobs agent is never started), so no locking is required; if a future Wolverine
    /// version starts a second agent, add an <c>Interlocked</c>/<c>lock</c> guard here rather than
    /// moving this field onto the agent.
    /// </summary>
    private HashSet<int>? _previousDeadOwners;

    /// <summary>
    /// Releases incoming/outgoing ownership held by node numbers that are confirmed dead: a number
    /// must be observed as owned-but-unregistered on TWO consecutive sweeps before its
    /// envelopes are released, and the release write names those numbers positively
    /// (<c>Filter.In(confirmed)</c>) rather than excluding a possibly-stale live snapshot
    /// (<c>Filter.Nin(live)</c>).
    ///
    /// Why this is sound (do not weaken to a single tick):
    ///  1. A number only enters the candidate set if some document already carries it as OwnerId.
    ///  2. A node cannot own anything before <c>INodeAgentPersistence.PersistAsync</c> has written
    ///     its node document (PersistAsync allocates the number and writes the doc before
    ///     returning, and the leader can only assign this store's durability agent from the
    ///     persisted node table).
    ///  3. The owned-set read happens BEFORE the live-set read, so "owned but not live" means the
    ///     node document existed at the earlier instant and was gone at the later one — i.e. it was
    ///     deleted on shutdown (NodeAgentController), never merely mid-registration.
    ///  4. Node numbers are monotonic and never reused (see the node-number-reuse decision in
    ///     CLAUDE.md), so a number issued after the previous tick cannot appear in the
    ///     previous tick's dead set. Together with (3), a confirmed number was dead for the whole
    ///     interval between the two ticks, not merely at one instant.
    ///
    /// (3) and (4) are independent on purpose: even if a future change reused freed node numbers,
    /// (3) would still exclude a starting node and the In(confirmed) whitelist would still exclude
    /// any number unobserved at both reads.
    ///
    /// An Ancillary store has no node documents of its own: it takes the live numbers from the Main store through
    /// <paramref name="mainStoreNodes"/> and judges only owners up to that list's high-water mark, as the RDBMS
    /// providers do. Without that list, or with an empty one, it releases nothing.
    ///
    /// Cost: a crashed node's envelopes are rescued one recovery interval later than before.
    /// Graceful shutdown is unaffected — it releases ownership directly via ReleaseAllOwnershipAsync.
    /// Residual (out of scope, see FOLLOWUPS): if a *live* node's document is deleted by a reaper
    /// while it is still claiming, its work is released after two ticks — the same semantic the RDBMS
    /// single-statement release has; closing it requires an ownership fencing token.
    /// </summary>
    internal async Task<int> ReleaseDeadNodeOwnershipAsync(CancellationToken token,
        Func<CancellationToken, ValueTask<ActiveNodes>>? mainStoreNodes = null)
    {
        // OWNED FIRST, LIVE SECOND. This order is load-bearing (see fact 3 above): it makes the
        // liveness check strictly later than the evidence of ownership, so a node that is merely
        // mid-registration can never produce the "owned but not live" pattern.
        var owned = new HashSet<int>();
        owned.UnionWith(await Incoming
            .Distinct(x => x.OwnerId, FilterDefinition<IncomingMessage>.Empty, cancellationToken: token)
            .ToListAsync(token));
        owned.UnionWith(await Outgoing
            .Distinct(x => x.OwnerId, FilterDefinition<OutgoingMessage>.Empty, cancellationToken: token)
            .ToListAsync(token));

        HashSet<int> live;
        var highWaterMark = 0;

        if (Role == MessageStoreRole.Main)
        {
            live = (await NodeDocs
                .Find(FilterDefinition<NodeDocument>.Empty)
                .Project(x => x.AssignedNodeNumber)
                .ToListAsync(token)).ToHashSet();
        }
        else
        {
            // Node documents live in the Main store only, so an Ancillary store's own collection is empty and
            // would condemn every owner. Without a node list from the Main store the sweep releases nothing.
            if (mainStoreNodes is null) return 0;

            var active = await mainStoreNodes(token);
            if (active.Numbers.Count == 0) return 0;

            live = active.Numbers.ToHashSet();
            highWaterMark = active.HighWaterMark;
        }

        // AnyNode (0) is by definition not "owned".
        live.Add(MongoConstants.AnyNode);

        // The list from the Main store can be up to one polling interval old. A node newer than the list is not
        // in it, and node numbers only grow, so owners above the high-water mark are not judged.
        var deadNow = owned.Where(n => !live.Contains(n) && (highWaterMark == 0 || n <= highWaterMark)).ToHashSet();
        var confirmed = _previousDeadOwners is null
            ? []
            : deadNow.Intersect(_previousDeadOwners).ToList();

        // Assigned on EVERY path, including the early return below: a tick that finds nothing dead
        // must not leave a stale set behind for the next tick to confirm against.
        _previousDeadOwners = deadNow;

        if (confirmed.Count == 0)
        {
            return 0;
        }

        var released = await releaseOwnedByAsync(MongoConstants.IncomingCollection, confirmed, token);
        released += await releaseOwnedByAsync(MongoConstants.OutgoingCollection, confirmed, token);
        return released;
    }

    /// <summary>
    /// Releases (sets <c>ownerId</c> to <see cref="MongoConstants.AnyNode"/>) the documents owned by the
    /// confirmed-dead node numbers, in bounded batches (GH-3971 parity): at most
    /// <see cref="DurabilitySettings.OrphanedMessageReleaseBatchSize"/> documents per write and at most
    /// <see cref="DurabilitySettings.OrphanedMessageReleaseMaxBatchesPerCycle"/> writes per sweep, so a
    /// node that died holding a large backlog cannot turn one sweep into an unbounded update. Whatever a
    /// sweep leaves behind stays owned by the (still confirmed-dead) number and is released by the next
    /// sweep — the two-tick soundness argument above is unaffected, because nothing here changes which
    /// numbers count as dead. A non-positive batch size falls back to one unbounded update, as the RDBMS
    /// providers without a bounded statement do. Returns how many documents this sweep released.
    /// </summary>
    private async Task<int> releaseOwnedByAsync(string collectionName, IReadOnlyCollection<int> deadOwners,
        CancellationToken token)
    {
        var collection = _database.GetCollection<BsonDocument>(collectionName);
        var ownedByDead = Builders<BsonDocument>.Filter.In(MongoConstants.OwnerIdElement, deadOwners);
        var release = Builders<BsonDocument>.Update.Set(MongoConstants.OwnerIdElement, MongoConstants.AnyNode);
        var batchSize = _options.Durability.OrphanedMessageReleaseBatchSize;

        if (batchSize <= 0)
        {
            var all = await collection.UpdateManyAsync(ownedByDead, release, cancellationToken: token);
            return (int)all.ModifiedCount;
        }

        var total = 0;
        for (var batch = 0; batch < Math.Max(1, _options.Durability.OrphanedMessageReleaseMaxBatchesPerCycle); batch++)
        {
            if (token.IsCancellationRequested) break;

            var ids = await collection.Find(ownedByDead)
                .Project(Builders<BsonDocument>.Projection.Include(MongoConstants.IdElement))
                .Limit(batchSize)
                .ToListAsync(token);
            if (ids.Count == 0) break;

            var result = await collection.UpdateManyAsync(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.In(MongoConstants.IdElement, ids.Select(x => x[MongoConstants.IdElement])),
                    ownedByDead),
                release, cancellationToken: token);
            total += (int)result.ModifiedCount;

            // A short batch means everything currently orphaned in this collection has been released.
            if (ids.Count < batchSize) break;
        }

        return total;
    }

    /// <summary>
    /// Best-effort orphan recovery for outgoing envelopes: reassign globally-owned (OwnerId == 0)
    /// outgoing messages to this node and hand them back to the sending agent for delivery,
    /// discarding any that have already expired. Mirrors the Cosmos durability agent's outgoing recovery.
    /// </summary>
    internal async Task RecoverOrphanedOutgoingAsync(IWolverineRuntime runtime, CancellationToken token)
    {
        var b = Builders<OutgoingMessage>.Filter;
        var filter = b.And(
            b.Eq(x => x.OwnerId, MongoConstants.AnyNode),
            b.Ne(x => x.Destination, null));

        var destinations = await Outgoing.Distinct(x => x.Destination, filter, cancellationToken: token).ToListAsync(token);

        foreach (var destinationStr in destinations)
        {
            if (destinationStr is null)
            {
                continue;
            }

            try
            {
                await recoverOutgoingForDestinationAsync(runtime, new Uri(destinationStr), token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // One destination that cannot be recovered (for example a transport this host does not register)
                // must not stop recovery for the others.
                runtime.LoggerFactory.CreateLogger<MongoDbMessageStore>()
                    .LogError(e, "Error trying to recover outgoing envelopes for {Destination}", destinationStr);
            }
        }
    }

    private async Task recoverOutgoingForDestinationAsync(IWolverineRuntime runtime, Uri destination,
        CancellationToken token)
    {
        var sendingAgent = runtime.Endpoints.GetOrBuildSendingAgent(destination);
        if (sendingAgent.Latched)
        {
            return;
        }

        var outgoing = await LoadOutgoingAsync(sendingAgent.Destination);
        // One pass, so an envelope that expires mid-tick lands in exactly one list.
        var expiredEnvelopes = new List<Envelope>();
        var goodEnvelopes = new List<Envelope>();
        foreach (var envelope in outgoing)
        {
            (envelope.IsExpired() ? expiredEnvelopes : goodEnvelopes).Add(envelope);
        }

        var expired = expiredEnvelopes.ToArray();
        var good = goodEnvelopes.ToArray();

        if (expired.Length > 0)
        {
            await DeleteOutgoingAsync(expired);
        }

        if (good.Length == 0)
        {
            return;
        }

        // CAS claim: only flip envelopes still globally owned. A competing node that
        // claimed one of these ids between our load and this write keeps it.
        var nodeNumber = runtime.DurabilitySettings.AssignedNodeNumber;
        var ids = good.Select(e => e.Id).ToList();
        var claim = await Outgoing.UpdateManyAsync(
            Builders<OutgoingMessage>.Filter.And(
                Builders<OutgoingMessage>.Filter.In(x => x.Id, ids),
                Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, MongoConstants.AnyNode)),
            Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, nodeNumber),
            cancellationToken: token);

        // Every matched document changes owner, so the modified count is the number this node won. All or none
        // needs no re-read; only a partial win has to ask which ids are now this node's.
        if (claim.ModifiedCount == 0)
        {
            return;
        }

        var won = good;
        if (claim.ModifiedCount < ids.Count)
        {
            var claimedIds = (await Outgoing.Distinct(x => x.Id,
                    Builders<OutgoingMessage>.Filter.And(
                        Builders<OutgoingMessage>.Filter.In(x => x.Id, ids),
                        Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, nodeNumber)),
                    cancellationToken: token).ToListAsync(token))
                .ToHashSet();
            won = good.Where(e => claimedIds.Contains(e.Id)).ToArray();
        }

        // The first row left is the one whose hand-off is in doubt. A failure may leave it with the sender, so only the
        // rows after it are released; a stop before the hand-off began releases it too.
        for (var i = 0; i < won.Length; i++)
        {
            var handoffStarted = false;
            try
            {
                token.ThrowIfCancellationRequested();
                handoffStarted = true;
                await sendingAgent.EnqueueOutgoingAsync(won[i]);
            }
            catch
            {
                // This node owns these rows now, and no recovery path releases a row that a live node owns.
                await releaseUnsentOutgoingAsync(runtime, destination, nodeNumber,
                    won.Skip(handoffStarted ? i + 1 : i).Select(e => e.Id).ToList());
                throw;
            }
        }
    }

    private async Task releaseUnsentOutgoingAsync(IWolverineRuntime runtime, Uri destination, int nodeNumber,
        IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            await Outgoing.UpdateManyAsync(
                Builders<OutgoingMessage>.Filter.And(
                    Builders<OutgoingMessage>.Filter.In(x => x.Id, ids),
                    Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, nodeNumber)),
                Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, MongoConstants.AnyNode));
        }
        catch (Exception e)
        {
            runtime.LoggerFactory.CreateLogger<MongoDbMessageStore>().LogError(e,
                "Error trying to release {Count} unsent outgoing envelopes for {Destination} back to any node",
                ids.Count, destination);
        }
    }
}