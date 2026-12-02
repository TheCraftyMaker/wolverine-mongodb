using MongoDB.Bson;
using MongoDB.Driver;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;

namespace Wolverine.MongoDB.Internals;

public partial class MongoDbMessageStore : IMessageStoreAdmin
{
    public async Task RebuildAsync()
    {
        await ClearAllAsync();
        await EnsureIndexesAsync();
    }

    public Task MigrateAsync() => EnsureIndexesAsync();

    private async Task EnsureIndexesAsync()
    {
        await Incoming.Indexes.CreateManyAsync(new[]
        {
            new CreateIndexModel<IncomingMessage>(
                Builders<IncomingMessage>.IndexKeys.Ascending(x => x.Status).Ascending(x => x.OwnerId)),
            // Compound index for the scheduled-message poll: Status == Scheduled && ExecutionTime <= now.
            new CreateIndexModel<IncomingMessage>(
                Builders<IncomingMessage>.IndexKeys.Ascending(x => x.Status).Ascending(x => x.ExecutionTime)),
            new CreateIndexModel<IncomingMessage>(
                Builders<IncomingMessage>.IndexKeys.Ascending(x => x.OwnerId).Ascending(x => x.ReceivedAt)),
            // RescheduleAsync and the scheduled-message queries filter by EnvelopeId.
            // (The reassignment CAS keys on _id — see ReassignIncomingAsync.)
            new CreateIndexModel<IncomingMessage>(
                Builders<IncomingMessage>.IndexKeys.Ascending(x => x.EnvelopeId)),
            new CreateIndexModel<IncomingMessage>(
                Builders<IncomingMessage>.IndexKeys.Ascending(x => x.KeepUntil),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
        });

        await Outgoing.Indexes.CreateManyAsync(new[]
        {
            // The only secondary index the outbox needs: every outgoing query that is not by _id leads with
            // OwnerId (LoadOutgoingAsync, the distinct-destinations recovery scan, the ownership releases and
            // the dead-node sweep). Nothing queries Destination alone or DeliverBy, so indexes on them would
            // only add a write to every outbox insert and delete.
            new CreateIndexModel<OutgoingMessage>(
                Builders<OutgoingMessage>.IndexKeys.Ascending(x => x.OwnerId).Ascending(x => x.Destination))
        });

        await DeadLetterDocs.Indexes.CreateManyAsync(new[]
        {
            // Serves the query order (sentAt, then _id), so a header-filtered query that reads every
            // candidate streams them in index order instead of sorting them all in memory.
            new CreateIndexModel<DeadLetterMessage>(
                Builders<DeadLetterMessage>.IndexKeys.Ascending(x => x.SentAt).Ascending(x => x.Id)),
            new CreateIndexModel<DeadLetterMessage>(Builders<DeadLetterMessage>.IndexKeys.Ascending(x => x.MessageType)),
            new CreateIndexModel<DeadLetterMessage>(Builders<DeadLetterMessage>.IndexKeys.Ascending(x => x.ExceptionType)),
            new CreateIndexModel<DeadLetterMessage>(Builders<DeadLetterMessage>.IndexKeys.Ascending(x => x.Replayable)),
            // The Guid-facing dead-letter operations (DeadLetterEnvelopeByIdAsync, MessageIds
            // queries, EditAndReplayAsync) key on envelopeId rather than _id, which follows the
            // message-identity unit. Mirrors the incoming envelopeId index above; without it every
            // dead-letter id lookup collection-scans.
            new CreateIndexModel<DeadLetterMessage>(Builders<DeadLetterMessage>.IndexKeys.Ascending(x => x.EnvelopeId)),
            new CreateIndexModel<DeadLetterMessage>(
                Builders<DeadLetterMessage>.IndexKeys.Ascending(x => x.ExpirationTime),
                new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
        });

        await BackfillDeadLetterEnvelopeIdsAsync();

        // Opt-in feature: provision the deduplication TTL index only when the host asked for it.
        if (Deduplication is MongoDbDeduplicationStore deduplication)
        {
            await deduplication.EnsureIndexesAsync();
        }

        // The control collection only exists for Balanced hosts: Solo has no peers to coordinate, and
        // gating here keeps a Solo deployment's collection set unchanged. Sweeping it below is
        // unconditional so a rebuild always clears everything.
        if (_options.Durability.Mode == DurabilityMode.Balanced)
        {
            var control = _database.GetCollection<ControlMessageDocument>(MongoConstants.ControlMessagesCollection);
            await control.Indexes.CreateManyAsync(new[]
            {
                new CreateIndexModel<ControlMessageDocument>(Builders<ControlMessageDocument>.IndexKeys
                    .Ascending(x => x.NodeId).Ascending(x => x.Posted)),
                new CreateIndexModel<ControlMessageDocument>(
                    Builders<ControlMessageDocument>.IndexKeys.Ascending(x => x.Expires),
                    new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
            });
        }

        // Node-event records: retain two weeks, then let TTL discard them.
        await RecordDocs.Indexes.CreateManyAsync(new[]
        {
            new CreateIndexModel<NodeRecordDocument>(
                Builders<NodeRecordDocument>.IndexKeys.Ascending(x => x.Timestamp),
                new CreateIndexOptions { ExpireAfter = TimeSpan.FromDays(14) })
        });
    }

    /// <summary>
    /// Copies <c>_id</c> into <c>envelopeId</c> for dead-letter documents written before the
    /// identity split, whose <c>_id</c> WAS the envelope Guid.
    /// <para>
    /// Correctness does not depend on this — <c>ForEnvelopeIds</c> keeps un-backfilled documents
    /// addressable — but it moves them onto the <c>envelopeId</c> index and drains the legacy
    /// shape so the compatibility branch can eventually be dropped. Idempotent: once a document
    /// carries a real <c>envelopeId</c> the filter no longer matches it. The aggregation-pipeline
    /// update needs MongoDB 4.2 or later.
    /// </para>
    /// <para>
    /// <see cref="MigrateAsync"/> — the startup storage migration, and the operator-facing entry
    /// point — is the only path that actually migrates anything. <see cref="RebuildAsync"/> reaches
    /// this method too, but only after <c>ClearAllAsync</c> has deleted every dead letter,
    /// so it is a destructive full reset rather than a migration and there is nothing left to
    /// backfill. Never recommend it as an upgrade step.
    /// </para>
    /// </summary>
    private Task BackfillDeadLetterEnvelopeIdsAsync()
    {
        var copyIdAcross = new PipelineUpdateDefinition<DeadLetterMessage>(
            PipelineDefinition<DeadLetterMessage, DeadLetterMessage>.Create(
                new BsonDocument("$set", new BsonDocument("envelopeId", "$_id"))));

        return DeadLetterDocs.UpdateManyAsync(PreSplitDeadLetters, copyIdAcross);
    }

    public async Task ClearAllAsync()
    {
        foreach (var name in MongoCollectionNaming.SystemCollections)
        {
            await _database.GetCollection<BsonDocument>(name).DeleteManyAsync(FilterDefinition<BsonDocument>.Empty);
        }

        // Drop every per-saga-type collection (wolverine_saga_*). The named system collections
        // above are fixed, but saga collections are created on demand per saga type, so they must
        // be enumerated. Dropping (rather than DeleteMany) also clears their indexes. Without this,
        // saga documents leak between compliance facts on the shared fixture database.
        //
        // The sweep stays PREFIX-coupled rather than resolver-coupled, and MongoCollectionNaming keeps
        // that correct from the other end: MapSagaCollection requires a saga name to stay inside the
        // prefix (so an explicitly mapped saga is still swept) and MapEntityCollection forbids an entity
        // name inside it (so application data is never dropped here). Both sides use the one predicate
        // below, so the two cannot drift apart.
        var sagaCollections = await (await _database.ListCollectionNamesAsync()).ToListAsync();
        foreach (var name in sagaCollections.Where(MongoCollectionNaming.IsSagaCollectionName))
        {
            await _database.DropCollectionAsync(name);
        }
    }

    public Task DeleteAllHandledAsync()
        => Incoming.DeleteManyAsync(Builders<IncomingMessage>.Filter.Eq(x => x.Status, EnvelopeStatus.Handled));

    public async Task<PersistedCounts> FetchCountsAsync()
    {
        return new PersistedCounts
        {
            Incoming = (int)await Incoming.CountDocumentsAsync(Builders<IncomingMessage>.Filter.Eq(x => x.Status, EnvelopeStatus.Incoming)),
            Scheduled = (int)await Incoming.CountDocumentsAsync(Builders<IncomingMessage>.Filter.Eq(x => x.Status, EnvelopeStatus.Scheduled)),
            Handled = (int)await Incoming.CountDocumentsAsync(Builders<IncomingMessage>.Filter.Eq(x => x.Status, EnvelopeStatus.Handled)),
            Outgoing = (int)await Outgoing.CountDocumentsAsync(FilterDefinition<OutgoingMessage>.Empty),
            DeadLetter = (int)await DeadLetterDocs.CountDocumentsAsync(FilterDefinition<DeadLetterMessage>.Empty)
        };
    }

    public async Task<IReadOnlyList<Envelope>> AllIncomingAsync()
        => (await Incoming.Find(FilterDefinition<IncomingMessage>.Empty).ToListAsync()).Select(x => x.Read()).ToList();

    public async Task<IReadOnlyList<Envelope>> AllOutgoingAsync()
        => (await Outgoing.Find(FilterDefinition<OutgoingMessage>.Empty).ToListAsync()).Select(x => x.Read()).ToList();

    public Task ReleaseAllOwnershipAsync()
        => releaseOwnershipAsync(Builders<IncomingMessage>.Filter.Ne(x => x.OwnerId, MongoConstants.AnyNode),
            Builders<OutgoingMessage>.Filter.Ne(x => x.OwnerId, MongoConstants.AnyNode));

    public Task ReleaseAllOwnershipAsync(int ownerId)
        => releaseOwnershipAsync(Builders<IncomingMessage>.Filter.Eq(x => x.OwnerId, ownerId),
            Builders<OutgoingMessage>.Filter.Eq(x => x.OwnerId, ownerId));

    private async Task releaseOwnershipAsync(FilterDefinition<IncomingMessage> incoming, FilterDefinition<OutgoingMessage> outgoing)
    {
        await Incoming.UpdateManyAsync(incoming, Builders<IncomingMessage>.Update.Set(x => x.OwnerId, MongoConstants.AnyNode));
        await Outgoing.UpdateManyAsync(outgoing, Builders<OutgoingMessage>.Update.Set(x => x.OwnerId, MongoConstants.AnyNode));
    }

    public async Task CheckConnectivityAsync(CancellationToken token)
        => await _database.RunCommandAsync((Command<BsonDocument>)new BsonDocument("ping", 1), cancellationToken: token);
}
