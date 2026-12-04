using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.MongoDB.Internals;

public partial class MongoDbMessageStore
{
    /// <summary>
    /// Moves dead-letter documents that have been flagged <c>Replayable</c> back into
    /// <c>wolverine_incoming_envelopes</c> as globally-owned Incoming envelopes, then removes
    /// them from the dead-letter queue. Mirrors the RDBMS
    /// <c>MoveReplayableErrorMessagesToIncomingOperation</c>; called from the durability agent's
    /// recovery loop so flagging a dead letter replayable actually re-delivers it.
    /// </summary>
    internal async Task ReplayDeadLettersAsync(CancellationToken token)
    {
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
                await DeadLetterDocs.UpdateOneAsync(
                    Builders<DeadLetterMessage>.Filter.Eq(x => x.Id, doc.Id),
                    Builders<DeadLetterMessage>.Update.Set(x => x.Replayable, false),
                    cancellationToken: token);
                continue;
            }

            var envelope = EnvelopeSerializer.Deserialize(doc.Body);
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
            // Batch store is all-or-nothing (F8): the common case (no duplicates in the batch)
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
            // node's number. The orphan-recovery loop only matches OwnerId == AnyNode, so the doc
            // is NOT re-picked while owned; it is rescued at the next Solo-mode startup, which
            // releases all ownership (NodeAgentController.StartLocally). Balanced-mode recovery of
            // this window is part of the multinode plan.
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

        var logger = runtime.LoggerFactory.CreateLogger<MongoDbMessageStore>();
        await RecoveryIsolation.RunEachAsync(listeners.OfType<string>(),
            (listener, t) => recoverIncomingForListenerAsync(runtime, listener, logger, t),
            (e, listener) => logger.LogError(e, "Error trying to recover messages from the inbox for listener {Listener}",
                listener),
            token);
    }

    /// <summary>
    /// One listener's share of <see cref="RecoverOrphanedIncomingAsync"/>.
    /// </summary>
    private async Task recoverIncomingForListenerAsync(IWolverineRuntime runtime, string listenerStr, ILogger logger,
        CancellationToken token)
    {
        var listener = new Uri(listenerStr);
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

        // The inbox keys are read before the hand-off: a listener marks an envelope received, which can rewrite the
        // destination that the key is made from, and then still throw.
        var keys = claimed.ToDictionary<Envelope, Envelope, string>(x => x, InboxIdentity, ReferenceEqualityComparer.Instance);

        // A local queue takes a batch one envelope at a time and can throw part way through it, so a batch call cannot
        // tell which envelopes it took. The envelope a single call threw on counts as not taken and is released with the rest.
        await RecoveryHandOff.HandOverAsync(claimed, envelope => circuit.EnqueueDirectlyAsync([envelope]),
            failedMayBeTaken: false, rest => releaseClaimedIncomingAsync(nodeNumber, rest.Select(x => keys[x])), logger,
            listener, token);
    }

    /// <summary>
    /// Gives rows this node claimed for recovery back to any node. A row that another node owns by now is left alone.
    /// </summary>
    private Task releaseClaimedIncomingAsync(int nodeNumber, IEnumerable<string> inboxIds)
        => Incoming.UpdateManyAsync(
            Builders<IncomingMessage>.Filter.And(
                Builders<IncomingMessage>.Filter.In(x => x.Id, inboxIds),
                Builders<IncomingMessage>.Filter.Eq(x => x.OwnerId, nodeNumber)),
            Builders<IncomingMessage>.Update.Set(x => x.OwnerId, MongoConstants.AnyNode));

    /// <summary>
    /// Node numbers observed as owned-but-unregistered on the previous recovery tick. Per-store
    /// state, not per-agent: <c>StartScheduledJobs</c> and <c>BuildAgent</c> each construct a new
    /// <c>MongoDbDurabilityAgent</c>, so "one agent per store" is not guaranteed by construction,
    /// while one dead-set per database is. Today the recovery loop is the only live caller (the
    /// scheduled-jobs agent is never started), so no locking is required; if a future Wolverine
    /// version starts a second agent, add an <c>Interlocked</c>/<c>lock</c> guard here rather than
    /// moving this field onto the agent.
    /// </summary>
    private HashSet<int>? _previousDeadOwners;

    /// <summary>
    /// Releases incoming/outgoing ownership held by node numbers that are confirmed dead: a number
    /// must be observed as owned-but-unregistered on TWO consecutive recovery ticks before its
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
    ///     CLAUDE.md, T4.6), so a number issued after the previous tick cannot appear in the
    ///     previous tick's dead set. Together with (3), a confirmed number was dead for the whole
    ///     interval between the two ticks, not merely at one instant.
    ///
    /// (3) and (4) are independent on purpose: even if a future change reused freed node numbers,
    /// (3) would still exclude a starting node and the In(confirmed) whitelist would still exclude
    /// any number unobserved at both reads.
    ///
    /// Cost: a crashed node's envelopes are rescued one recovery interval later than before.
    /// Graceful shutdown is unaffected — it releases ownership directly via ReleaseAllOwnershipAsync.
    /// Residual (out of scope, see FOLLOWUPS): if a *live* node's document is deleted by a reaper
    /// while it is still claiming, its work is released after two ticks — the same semantic the RDBMS
    /// single-statement release has; closing it requires an ownership fencing token.
    ///
    /// A store that is not Main (Ancillary) has no node documents of its own. Every node registers in the
    /// Main store, and the OwnerId it writes here is the number the Main store allocated. So this store
    /// reads the live numbers from <paramref name="mainStoreNodes"/>, and facts 1-4 hold with "node
    /// document" meaning the document in the Main store, on these conditions:
    ///  - The live numbers are read on every sweep, after the owned set, never from a cache. A list taken
    ///    before the owned read can miss a node that registered and claimed rows after it was taken. That
    ///    breaks fact 3, and the rows of that live node would be released.
    ///  - An empty list is not evidence: the node running this sweep is itself registered in the Main
    ///    store, so the lookup failed or read the wrong store. The sweep releases nothing. A missing
    ///    <paramref name="mainStoreNodes"/> releases nothing either, and a failed lookup throws before any
    ///    release.
    ///  - A sweep that cannot judge liveness keeps the previous dead set, as a sweep that throws does. A later
    ///    sweep can then confirm a number seen dead on two judged sweeps that are not consecutive. That stays
    ///    sound: each of those sweeps read the owned set before the live set (3), and a number that was dead
    ///    once never registers again (4).
    /// </summary>
    /// <param name="token">Cancels the sweep.</param>
    /// <param name="mainStoreNodes">
    /// The node persistence of the Main store. Read only when this store is not Main; the Main store reads its
    /// own node collection.
    /// </param>
    internal async Task<int> ReleaseDeadNodeOwnershipAsync(CancellationToken token, INodeAgentPersistence? mainStoreNodes = null)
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

        // With no row owned, no owner can be dead, so the sweep does not read the live set at all.
        owned.Remove(MongoConstants.AnyNode);
        if (owned.Count == 0)
        {
            _previousDeadOwners = [];
            return 0;
        }

        var live = await liveNodeNumbersAsync(mainStoreNodes, token);

        var deadNow = DeadOwners(owned, live, Role);
        if (deadNow is null)
        {
            return 0;
        }

        var confirmed = _previousDeadOwners is null
            ? []
            : deadNow.Intersect(_previousDeadOwners).ToList();

        // Assigned on every judged path, including the early return below: a tick that finds nothing
        // dead must not leave a stale set behind for the next tick to confirm against.
        _previousDeadOwners = deadNow;

        if (confirmed.Count == 0)
        {
            return 0;
        }

        var released = await releaseOwnedByAsync(MongoConstants.IncomingCollection, confirmed, token);
        released += await releaseOwnedByAsync(MongoConstants.OutgoingCollection, confirmed, token);
        return released;
    }

    private async Task<IReadOnlySet<int>> liveNodeNumbersAsync(INodeAgentPersistence? mainStoreNodes,
        CancellationToken token)
    {
        if (Role == MessageStoreRole.Main)
        {
            return (await NodeDocs
                .Find(FilterDefinition<NodeDocument>.Empty)
                .Project(x => x.AssignedNodeNumber)
                .ToListAsync(token)).ToHashSet();
        }

        if (mainStoreNodes is null)
        {
            return new HashSet<int>();
        }

        var nodes = await mainStoreNodes.LoadAllNodesAsync(token);
        return nodes.Select(x => x.AssignedNodeNumber).ToHashSet();
    }

    /// <summary>
    /// The owners that hold rows but are not live, or <c>null</c> when <paramref name="live"/> cannot judge them:
    /// a store that is not Main got an empty list from the Main store, which is no evidence that any owner is dead.
    /// The Main store reads its own node collection, so an empty list there means that no node is registered.
    /// </summary>
    internal static HashSet<int>? DeadOwners(IEnumerable<int> owned, IReadOnlySet<int> live, MessageStoreRole role)
    {
        if (role != MessageStoreRole.Main && live.Count == 0)
        {
            return null;
        }

        // AnyNode (0) is by definition not "owned".
        return owned.Where(n => n != MongoConstants.AnyNode && !live.Contains(n)).ToHashSet();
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
        var ownedByDead = Builders<BsonDocument>.Filter.In("ownerId", deadOwners);
        var release = Builders<BsonDocument>.Update.Set("ownerId", MongoConstants.AnyNode);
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
                .Project(Builders<BsonDocument>.Projection.Include("_id"))
                .Limit(batchSize)
                .ToListAsync(token);
            if (ids.Count == 0) break;

            var result = await collection.UpdateManyAsync(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.In("_id", ids.Select(x => x["_id"])),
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

        var logger = runtime.LoggerFactory.CreateLogger<MongoDbMessageStore>();
        await RecoveryIsolation.RunEachAsync(destinations.OfType<string>(),
            (destination, t) => recoverOutgoingForDestinationAsync(runtime, destination, logger, t),
            (e, destination) => logger.LogError(e, "Error trying to recover outbox messages for destination {Destination}",
                destination),
            token);
    }

    /// <summary>
    /// One destination's share of <see cref="RecoverOrphanedOutgoingAsync"/>.
    /// </summary>
    private async Task recoverOutgoingForDestinationAsync(IWolverineRuntime runtime, string destinationStr, ILogger logger,
        CancellationToken token)
    {
        var sendingAgent = runtime.Endpoints.GetOrBuildSendingAgent(new Uri(destinationStr));
        if (sendingAgent.Latched)
        {
            return;
        }

        var outgoing = await LoadOutgoingAsync(sendingAgent.Destination);
        var expired = outgoing.Where(x => x.IsExpired()).ToArray();
        var good = outgoing.Where(x => !x.IsExpired()).ToArray();

        if (expired.Length > 0)
        {
            await DeleteOutgoingAsync(expired);
        }

        if (good.Length == 0)
        {
            return;
        }

        // CAS claim: only flip envelopes still globally owned. A competing node that
        // claimed one of these ids between our load and this write keeps it. The claim and the re-read take no token: a
        // stop that cancels the reply after the server applied the claim would leave the rows owned and never released.
        var nodeNumber = runtime.DurabilitySettings.AssignedNodeNumber;
        var ids = good.Select(e => e.Id).ToList();
        var claim = await Outgoing.UpdateManyAsync(
            Builders<OutgoingMessage>.Filter.And(
                Builders<OutgoingMessage>.Filter.In(x => x.Id, ids),
                Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, MongoConstants.AnyNode)),
            Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, nodeNumber));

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
                        Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, nodeNumber))).ToListAsync())
                .ToHashSet();
            won = good.Where(e => claimedIds.Contains(e.Id)).ToArray();
        }

        // The sending agent may already hold the envelope it threw on, so only the envelopes after it are released.
        await RecoveryHandOff.HandOverAsync(won, envelope => sendingAgent.EnqueueOutgoingAsync(envelope).AsTask(),
            failedMayBeTaken: true, rest => releaseClaimedOutgoingAsync(nodeNumber, rest), logger, sendingAgent.Destination,
            token);
    }

    /// <summary>
    /// Gives outbox rows this node claimed for recovery back to any node. A row that another node owns by now is left alone.
    /// </summary>
    private Task releaseClaimedOutgoingAsync(int nodeNumber, IReadOnlyList<Envelope> envelopes)
        => Outgoing.UpdateManyAsync(
            Builders<OutgoingMessage>.Filter.And(
                Builders<OutgoingMessage>.Filter.In(x => x.Id, envelopes.Select(e => e.Id)),
                Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, nodeNumber)),
            Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, MongoConstants.AnyNode));
}
