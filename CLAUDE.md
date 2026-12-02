# Wolverine.MongoDB

## Overview

Native MongoDB persistence provider for Wolverine's transactional inbox/outbox. Implements `IMessageStore` directly against the MongoDB .NET driver. No EF Core dependency.

**Package:** `Wolverine.MongoDB` (NuGet; see `Directory.Build.props` for the current version: `1.1.0` as of the [1.1.0] CHANGELOG entry)  
**Targets:** .NET 9, .NET 10  
**Dependencies:** `WolverineFx 6.65.1` (submodule `external/wolverine` at `V6.65.1`), `MongoDB.Driver 3.x`  
**Constraint:** MongoDB must run as a replica set (transactions require it).

---

## Repository Layout

```
src/Wolverine.MongoDB/              ← Library (NuGet package)
  WolverineMongoDbExtensions.cs     ← Public API: UseMongoDbPersistence()
  MongoDbPersistenceOptions.cs      ← Public API: tuning (LockLeaseDuration) + Map*Collection overrides
  MongoDbUnitOfWork.cs              ← Public API: session-bound write helper
  Internals/                        ← All implementation (internal)
    SagaFrames.cs                   ← Saga codegen frames + MongoSagaOperations helpers
    EntityFrames.cs                 ← Generic entity codegen frames + MongoEntityOperations helpers
    MongoDbSagaStoreDiagnostics.cs  ← ISagaStoreDiagnostics implementation
    MongoCollectionNaming.cs        ← Collection-name resolver: mappings + collision claims
    MongoDbCollectionNamePolicy.cs  ← IHandlerPolicy that claims a collection per persisted type
    MongoTransactionOptions.cs      ← The TransactionOptions every library-opened transaction carries
    EntityQueryFrames.cs            ← [All]/[FirstOrDefault]/[Queryable] read frames (non-forcing session)
    MongoDbDeduplicationStore.cs    ← Dedup store (envelope-aware claim + claim lookup) over wolverine_deduplication (opt-in)
    MongoDbRecurringMessageStore.cs ← IRecurringMessageStore over wolverine_recurring_messages (opt-in, Main only)
    ControlMessageDocument.cs       ← Document shape for wolverine_control_messages (Balanced only)
    Transport/                      ← mongocontrol transport: endpoint, sender, listener (Balanced-mode node control)
src/Wolverine.MongoDB.Tests/        ← Integration tests (needs Wolverine source clone)
  MongoDbSagaHost.cs                ← ISagaHost implementation for compliance suites
  string_saga_storage_compliance.cs ← StringIdentifiedSagaComplianceSpecs<MongoDbSagaHost>
  guid_saga_storage_compliance.cs   ← GuidIdentifiedSagaComplianceSpecs (+ int, long)
  saga_atomicity.cs                 ← Custom atomicity, OCC, completion, and idempotency tests
  saga_multinode.cs                 ← [Category=multinode] cross-node exactly-once saga test
  storage_action_compliance.cs      ← Wolverine's upstream StorageActionCompliance ([Entity]/IStorageAction<T>)
  entity_atomicity.cs               ← Custom entity write + outbox atomicity, saga/entity coexistence
  entity_multinode.cs               ← [Category=multinode] cross-node entity persistence
  saga_store_diagnostics.cs         ← ISagaStoreDiagnostics integration coverage
  transaction_write_concern.cs      ← Command-monitoring proof that every transaction is majority+journaled
  collection_naming.cs              ← Unit facts: default-name pins, collision axes, mapping API (no Docker)
  collection_name_collision_guard.cs← Host facts: collision refused at StartAsync; mapping honoured end to end
  leadership_election_compliance.cs ← Upstream LeadershipElectionCompliance over a TCP control endpoint ([Category=multinode], un-gated)
  control_queue_leadership_election_compliance.cs ← The same battery over the native mongocontrol transport (one fact excluded in CI)
  exclusive_listener_recovery_compliance.cs ← Upstream ExclusiveListenerRecoveryCompliance (GH-3590)
  core_type_name_collision_compliance.cs ← Upstream CoreTypeNameCollisionCompliance (GH-3907)
  recurring_message_compliance.cs   ← Upstream RecurringMessageCompliance (hosted via a RavenDb-style Bridge; the one Weasel-bound fact is replaced, see FOLLOWUPS)
  node_reregistration.cs            ← 6.38 INodeAgentPersistence contract: heartbeat miss, reregister, atomic claim
  retry_retention.cs                ← A retry never revives a Handled row; Incoming retries drop keepUntil, restore the payload
  incoming_claim.cs                 ← TryClaimIncomingAsync: per-row conditional claim, returns only the rows this call won
  reassign_incoming.cs              ← ReassignIncomingAsync: release by id alone, claim guarded by OwnerId == AnyNode
  deduplication_store_compliance.cs ← Upstream DeduplicationStoreCompliance under both modes (Bridge; 12 SQL-bound facts replaced)
  persistence_provider_precedence.cs← IsCatchAll: selective providers win in mixed persistence, both orders
  dead_letter_replayable_filter.cs  ← Tri-state Replayable filter on query/discard/replay
  outbox_batching.cs                ← WasPersistedInOutbox + the batch StoreOutgoingAsync (one bulk update, all-or-nothing)
  entity_query_attributes.cs        ← [All]/[FirstOrDefault]/[Queryable] incl. session use proven on generated source
  after_commit_integration.cs / after_commit_http.cs ← AfterCommit ordering after commit + flush
  logical_message_deduplication.cs  ← Framework-level dedup facts incl. the single release after a rollback
  recurring_messages.cs             ← MongoDB-specific recurring-store facts (cross-node pause, trigger refusal)
  node_record_pruning.cs / orphan_sweep_settings.cs ← Durability maintenance settings honoured by the agent
demo/                               ← Separate solution, references package from CI nupkg
  src/OrderDemo.Application/Sagas/
    OrderFulfillmentSaga.cs         ← Demo saga: Guid id, start/continue/complete lifecycle
  src/OrderDemo.Application/Notes/
    OrderNoteHandler.cs             ← Demo [Entity]/Insert|Update|Delete<OrderNote> handlers
  src/OrderDemo.Application/Audit/
    RecordOrderAuditHandler.cs      ← Demo MongoDbUnitOfWork example (no repository layer)
  src/OrderDemo.Infrastructure/Projectors/
    FulfillmentStatusProjector.cs   ← Demo saga-cascade-event consumer (delivery-status read model)
  tests/OrderDemo.IntegrationTests/
    SagaFlowTests.cs                ← 8 saga integration tests (start, ship, complete, cascade, etc.)
    OrderNoteFlowTests.cs           ← Entity persistence flow tests
    OrderAuditTests.cs              ← MongoDbUnitOfWork atomicity tests
.github/workflows/
  ci.yml                            ← Library tests (single-node + multinode steps) + pack; demo tests against fresh nupkg
  publish.yml                       ← NuGet push on v* tag
  security.yml                      ← Trivy vulnerability scan
```

---

## How the Library Works

### Public API

Three public entry points:
- `opts.UseMongoDbPersistence(databaseName, configure?)`: one-line registration. It:
  1. Registers `MongoDbMessageStore` as `IMessageStore`
  2. Registers `IMongoDatabase` from the DI-provided `IMongoClient`
  3. Inserts `MongoDbPersistenceFrameProvider` into Wolverine's code-generation pipeline
- `MongoDbPersistenceOptions`: tuning options passed via the `configure` callback. Exposes `LockLeaseDuration` (default 1 minute) and the explicit collection-mapping API `MapSagaCollection<TSaga>(name)` / `MapEntityCollection<TEntity>(name)` (plus `Type` overloads) — see "Collection-name collisions are refused, never auto-resolved".
- `MongoDbUnitOfWork`: session-bound write helper. Handlers accept it as a parameter; the
  generated frame constructs it from the open `IClientSessionHandle`. Every write through
  `MongoDbUnitOfWork.Collection<T>()` automatically participates in the transaction.

### Core Implementation (partial class `MongoDbMessageStore`)

| File | Implements |
|------|-----------|
| `MongoDbMessageStore.cs` | `IMessageStore` root, collection references, Balanced-mode startup warning |
| `MongoDbMessageStore.Inbox.cs` | `IMessageInbox` — store/mark/recover incoming envelopes |
| `MongoDbMessageStore.Outbox.cs` | `IMessageOutbox` — persist/relay/mark outgoing envelopes |
| `MongoDbMessageStore.DeadLetters.cs` | `IDeadLetters` — failed messages, replay |
| `MongoDbMessageStore.Admin.cs` | `IMessageStoreAdmin` — collection/index creation, rebuild, dead-letter `envelopeId` backfill |
| `MongoDbMessageStore.NodeAgents.cs` | `IAgentFamily` — node registry, agent assignments, node-record trimming |
| `MongoDbMessageStore.Locking.cs` | Leader election via configurable-lease findAndModify lock document |
| `MongoDbMessageStore.ScheduledMessages.cs` | Scheduled message polling with atomic claim |
| `MongoDbMessageStore.Durability.cs` | Recovery loops; CAS outgoing claim; dead-node ownership release |

### Transaction Integration

| File | Role |
|------|------|
| `MongoDbEnvelopeTransaction.cs` | `IEnvelopeTransaction` — writes inbox/outbox envelopes on the handler's open session; rolls it back |
| `MongoDbPersistenceFrameProvider.cs` | Code-gen: detects MongoDB types, injects transactional frame; saga members |
| `TransactionalFrame.cs` | Generated code frame: `StartSession → StartTransaction(MongoTransactionOptions.Durable) → handler → Commit` |
| `MongoTransactionOptions.cs` | The write/read concern every library-opened transaction restates (handle-level concerns do not survive into a transaction) |

### Saga Implementation

| File | Role |
|------|------|
| `SagaFrames.cs` | `LoadSagaFrame`, `InsertSagaFrame`, `UpdateSagaFrame`, `DeleteSagaFrame` emitted by the provider; `MongoSagaOperations` static helpers (load/insert/update/delete on the session) |

### Entity Persistence Implementation

| File | Role |
|------|------|
| `EntityFrames.cs` | `LoadEntityFrame`, `MongoUpsertEntityFrame`, `MongoDeleteEntityByVariableFrame` emitted by the provider for non-`Saga` types; `MongoEntityOperations` static helpers (load/upsert/delete + `ApplyStorageActionAsync<T>` on the session) |

Generic `[Entity]` loads and `Insert<T>`/`Update<T>`/`Store<T>`/`Delete<T>`/`IStorageAction<T>`
return-value side effects for plain (non-saga) document types. `MongoDbPersistenceFrameProvider`'s
write/load frame factories (`DetermineInsertFrame`/`DetermineUpdateFrame`/`DetermineLoadFrame`) branch
on `variable.VariableType.CanBeCastTo<Saga>()`: `Saga` subclasses keep the existing version-guarded
saga frames untouched; everything else routes to the entity frames above. `DetermineStoreFrame` (used
by `Store<T>`), `DetermineStorageUpdateFrame` (used by `Update<T>`), `DetermineDeleteFrame(Variable, …)`
(the generic single-variable overload used by `Delete<T>`) and `DetermineStorageActionFrame` (used by
`IStorageAction<T>`) are entity-only — `SagaChain` calls `DetermineUpdateFrame` and the two-variable
delete overload, and a saga type on any of the four throws at codegen (LD4, below).

### Saga Store Diagnostics Implementation

| File | Role |
|------|------|
| `MongoDbSagaStoreDiagnostics.cs` | `ISagaStoreDiagnostics` implementation: `GetRegisteredSagasAsync`/`ReadSagaAsync`/`ListSagaInstancesAsync`, registered as a singleton by `UseMongoDbPersistence` |

Read-only, reflection-driven surface for saga-explorer tooling (mirrors `RavenDbSagaStoreDiagnostics`).
Saga descriptors are tagged `"MongoDb"` and indexed by both `FullName` and short `Name`.
The index reads every root chain in `HandlerGraph.Chains` and the chains in its `ByEndpoint`. Under
`MultipleHandlerBehavior.Separated`, a message that several saga types handle gets one saga chain per saga type there, the
same set as core's internal `HandlerGraph.SagaChains()`.
`ListSagaInstancesAsync`'s `count` argument is clamped to `[0, 1000]`. Reads go directly against the
`wolverine_saga_<type>` collections the saga frames write to, matching on native `_id` (no string
coercion, unlike Cosmos/RavenDb).

### MongoDB Collections

| Collection | Purpose |
|------------|---------|
| `wolverine_incoming_envelopes` | Inbox (idempotency, durable queues) |
| `wolverine_outgoing_envelopes` | Outbox (pending broker delivery) |
| `wolverine_dead_letters` | Failed messages + exception info. `_id` follows `Durability.MessageIdentity` (the envelope Guid in `IdOnly`, an identity-derived Guid in `IdAndDestination`); the framework-facing envelope Guid is the separate `envelopeId` element |
| `wolverine_nodes` | Node registry (heartbeat, capabilities) |
| `wolverine_node_assignments` | Agent-to-node mapping |
| `wolverine_deduplication` | Dedup claims (`_id` = deduplication id, `expires` TTL); only when `MessageDeduplicationMode` is not `None` |
| `wolverine_recurring_messages` | Recurring-schedule tracking (`_id` = schedule name); only when `EnableRecurringMessages` on the Main store |
| `wolverine_control_messages` | Inter-node control messages (Balanced only): `_id` = envelope id, `nodeId`, `body`, `expires` (TTL) |
| `wolverine_saga_<lowercased-type>` | One collection per saga type (e.g. `wolverine_saga_orderfulfillmentsaga`) |
| `<lowercased-entity-type>` | One un-prefixed collection per app entity type persisted via `[Entity]`/`Insert`/`Update`/`Store`/`Delete<T>` (e.g. `OrderNote` → `ordernote`) — application-owned, not swept by `ClearAllAsync`/`RebuildAsync` |

### Key Design Decisions

- **Hot path uses `findAndModify`** (single-doc atomic ops), not multi-doc transactions. Transactions only for handler atomicity (domain write + outbox in one commit).
- **Inbox idempotency:** unique `_id` index; duplicate insert → `DuplicateKeyException` → treated as already-processed.
- **Scheduled messages — both phases of the poll assert the same predicate:** `PublishDueScheduledMessagesAsync` captures one `now`, selects `Status == Scheduled && ExecutionTime <= now`, and the per-document `FindOneAndUpdate` claim (`TryClaimDueScheduledMessageAsync`) re-asserts **both** conjuncts against that same captured `now` — never a fresh `DateTimeOffset.UtcNow`, so the two filters truncate identically against `ExecutionTime`'s millisecond-precision BSON Date. The conjuncts guarantee different things and neither is redundant: `Status == Scheduled` gives exactly-once across competing nodes (and absorbs a concurrent `CancelAsync`, which deletes the document, leaving nothing to match); `ExecutionTime <= now` exists because `IScheduledMessages.RescheduleAsync` writes only `ExecutionTime` and leaves the status alone, so without it a message rescheduled into the future between select and claim is claimed and executed early. **Deliberate divergence from Cosmos/SQL Server/Postgres**, which all claim without rechecking anything (Cosmos's unguarded `ReplaceItemAsync` actively clobbers a concurrent reschedule) — do not "restore parity": narrowing the claim can only refuse (the document is re-selected next tick), never double-publish or lose a message. If the per-document loop is ever collapsed into a set-based `UpdateMany`, the `ExecutionTime <= now` conjunct must ride along in the batch filter. Residual (documented, not fixed — inherent to every provider): a reschedule landing *after* the claim is lost silently, because the document is already `Incoming` and `RescheduleAsync` returns `Task` with no matched count.
- **Node coordination:** lock document with configurable-lease TTL expiry via `findAndModify` (approximates PostgreSQL advisory locks). Both Solo and Balanced modes are supported.
- **Configurable leader lease:** `MongoDbPersistenceOptions.LockLeaseDuration` (default 1 min). `HasLeadershipLock()` reports `false` once 75% of the lease has elapsed — the node stops acting as leader before another can legitimately take over. Clocks must be synchronized to well within the lease duration.
  Wolverine renews the lease once per `HealthCheckPollingTime`, so a lease under 4/3 of it makes the leader step down on every health
  check; `LeaseCoversHealthCheck` backs a startup warning in `warnOnBalancedMode`. It warns rather than refuses because the multinode
  tests run a 5 s lease against the default 10 s interval.
- **Agent-assignment removal is node-scoped; assignment *writes* are not:** `wolverine_node_assignments` holds exactly one document per
  agent URI (`_id` = the URI, `nodeId` = the owner), so ownership transfers by overwriting `nodeId`, which is why
  `AddAssignmentAsync`/`AssignAgentsAsync` upsert unscoped on purpose, matching Postgres's `on conflict (id) do update set node_id`.
  `RemoveAssignmentAsync` therefore filters on `_id` **and** `nodeId` (`MongoDbMessageStore.NodeAgents.cs`):
  `NodeAgentController.StopAgentAsync` always passes its own `UniqueNodeId` ("remove *my* claim") and issues the removal even when this
  node was never running the agent, so an unscoped delete lets a node that no longer owns an agent wipe the document that now belongs to
  another node. Because `LoadAllNodesAsync` attributes a URI to exactly one node, the duplicate start that follows is invisible to
  Wolverine's split-brain detection. **This is a hard requirement, not parity or defence in depth.** Core carries a `removeAssignment:
  false` path for GH-4407 precisely because an unscoped delete produced duplicates: `NodeAgentController.cs:566-569` names the failure
  ("on a store whose delete was not owner-scoped, taking it along made the leader read the agent as unassigned and place it again, which
  started the next duplicate"), the reconciliation sweep is the caller that needs the flag (`NodeAgentController.Reconcile.cs:175-176`),
  and `removing_an_assignment_owned_by_another_node_is_a_no_op` (`NodePersistenceCompliance.cs:240-252`) fails any store that ignores
  `nodeId`. At V6.65.1 **every** provider scopes the delete. The two document stores added it for GH-4407: RavenDb loads the document
  under optimistic concurrency and returns early when `existing.NodeId != nodeId` (`RavenDbMessageStore.NodeAgents.cs:233-256`), Cosmos
  reads it and deletes under `IfMatchEtag` behind the same `NodeId` check (`CosmosDbMessageStore.NodeAgents.cs:266-290`), and each of the
  five SQL providers has its own node-persistence class, all filtering on `id` and `node_id` in the delete itself, which is why they carry
  no GH-4407 note (`PostgresqlNodePersistence.cs:262-268`, `SqlServerNodePersistence.cs:402-413`). Do **not** "fix" the writes into
  node-scoped operations: that breaks ownership transfer and the `NodePersistenceCompliance` assignment facts.
  - **The upstream stop-before-start ordering never reaches leader failover, which is why the scoped delete has to hold on its own.**
    `ReassignAgent` does confirm the agent gone at the source before cascading the start to the destination (`ReassignAgent.cs:18-41`,
    batch form at `:76-107`), but at V6.65.1 the mechanism is `AgentWorkConfirmation.AwaitAsync(..., AgentPresenceDirection.Gone, ...)`,
    not a `DeliverWithin` on the reply envelope, and the batch variant sizes its reply window with `AgentBatchTimeouts.ReplyWindowFor`
    (`ReassignAgent.cs:144-148`): 30 seconds plus 1 second per agent, rising to 30 seconds per agent above 20 agents. None of it applies
    on failover. `ReassignAgent` is constructed only from an assignment grid that already names an owner or a pending destination
    (`AssignmentGrid.Agent.cs:154`, `:173` and `:220`); a fourth site builds one from observed running agents (`AssignmentGrid.cs:341`,
    inside `FindDelta`) but has no production caller at V6.65.1, only `CoreTests` ones; `OriginalNode` is populated only from *persisted*
    active agents (`AssignmentGrid.Agent.cs:60-63`) and the destination writes its assignment document only after the agent is up
    (`NodeAgentController.cs:404-440`); `PendingNode` comes from the outgoing leader's in-memory ledger, which the next leader does not
    inherit. So a new leader reads the agent as unplaced. For `LeaderTakeoverHoldEvaluations` evaluations after election it withholds a
    bare first-time placement, except for the orphans of a stale node (`holdUnplacedAgentsAfterTakeover`,
    `NodeAgentController.EvaluateAssignments.cs:361`). A start that outlasts that hold still ends in a bare `AssignAgent` with no stop in
    front of it, and the second copy starts.
  - **`TryClaimAssignmentAsync` is the conditional write, and it is a member in its own right rather than a condition bolted onto the
    unconditional ones.** It claims an agent only when no node owns it and reports whether the document is this node's afterwards
    (`INodeAgentPersistence.cs:37-44` at V6.65.1), with all three outcomes pinned by `NodePersistenceCompliance.cs:267-303`. This provider
    implements it as an `_id`-unique `InsertOneAsync` whose duplicate-key branch reads who owns the existing document
    (`TryClaimAssignmentAsync` in `MongoDbMessageStore.NodeAgents.cs`). Core calls it from the reconciliation sweep only
    (`NodeAgentController.Reconcile.cs:186`); the start path still goes through `AddAssignmentAsync` (`NodeAgentController.cs:541-553`).
    Read this before reaching for a conditional `AddAssignmentAsync`: the conditional path already exists under its own name, and
    `add_assignment_moves_the_row_to_the_new_node` (`NodePersistenceCompliance.cs:254-265`) needs the unconditional one to stay
    unconditional.
- **`LoadOutgoingAsync` is owner-scoped and batch-limited:** only envelopes with `OwnerId == 0` (globally-owned / unclaimed) are returned, capped at `Durability.RecoveryBatchSize`. Envelopes owned by a live node are in-flight and must never be handed to recovery.
- **CAS-guarded outgoing recovery:** `RecoverOrphanedOutgoingAsync` uses a filter guard (`OwnerId == AnyNode`) on the claim
  `UpdateMany` and, when the claim's modified count shows a partial win, re-reads which ids this node actually won before
  enqueuing — prevents double-sends when two nodes race for the same orphaned envelopes. A claim that won all or none skips the
  re-read.
- **Incoming claim is one conditional update per envelope:** `TryClaimIncomingAsync(ownerId, envelopes)` updates one document per
  envelope. The filter is `_id` plus `OwnerId == AnyNode` plus `Status == Incoming`. A row counts as won only when
  `ModifiedCount == 1`, and only the won envelopes come back, with `OwnerId` set. One update per document takes no multi-document
  lock, so two recovery passes that read the same page in opposite orders cannot deadlock. The `Status` guard keeps a row that a
  retry moved back to Scheduled (owned by `AnyNode` again) from running before its delay. The RDBMS providers guard the same status.
  `RecoverOrphanedIncomingAsync` claims each page through it and enqueues the returned winners. `ReassignIncomingAsync` stays one
  bulk `UpdateMany`. A release to `AnyNode` matches by id alone, because it frees rows this node owns. A claim for a real node
  through it keeps the `OwnerId == AnyNode` guard, so a row another node took is not stolen.
- **Dead-node ownership release is two-tick-confirmed (Balanced mode only):** the orphan sweep — its own loop at
  `OrphanedMessageSweepPollingTime`, never created in Solo mode — calls `ReleaseDeadNodeOwnershipAsync`, which releases in bounded batches
  (`OrphanedMessageReleaseBatchSize` × `OrphanedMessageReleaseMaxBatchesPerCycle`, remainder on the next sweep; a tick is one sweep). It
  computes the node numbers that are *owned* in `wolverine_incoming_envelopes`/`wolverine_outgoing_envelopes` but have no live
  `wolverine_nodes` document, and releases only the numbers that were **also** dead on the previous tick (`Filter.In(confirmed)`, never
  `Filter.Nin(liveSnapshot)`). Reading the owned set *before* the live set, plus monotonic never-reused node numbers (see the
  node-number-reuse decision below), means a number confirmed dead was dead for the whole interval — a node that registers and claims
  between the read and the write can never be released. Cost: a crashed node's envelopes are rescued one recovery interval later. An
  Ancillary store has no node documents, so it takes the live numbers from `ActiveNodeNumberCache` (the Main store's list) and judges only
  owners up to the cache's high-water mark; with no list it releases nothing. Still runs before orphan recovery so released envelopes are
  re-claimable in the same tick. **A future change to reuse freed node numbers would invalidate this argument** — see the soundness comment
  on the method.
- **Handled markers expire via `KeepUntil` TTL:** `IncomingMessage` maps `envelope.KeepUntil` into the document. The TTL index on `keepUntil` automatically removes handled markers. Previously, `KeepUntil` was dropped, causing unbounded inbox growth.
- **Dead-letter TTL is opt-in:** `ExpirationTime` is only written when `Durability.DeadLetterQueueExpirationEnabled == true`. With the default `false`, dead letters are retained forever (matching RDBMS providers). The TTL index ignores documents without the `expirationTime` field.
- **Dead-letter identity follows `Durability.MessageIdentity` (2026-09-08):** the `_id` is `envelope.Id` in the default `IdOnly` mode and
  a deterministic SHA-256-derived Guid of `InboxIdentity(envelope)` in `IdAndDestination` (`DeadLetterIdentity.Derive`, selected by
  `MongoDbMessageStore.DeadLetterKey`); the framework-facing Guid lives in `envelopeId`, exactly as `IncomingMessage` splits the two.
  Before this, `MoveToDeadLetterStorageAsync` upserted on the bare envelope Guid, so in `IdAndDestination` a second failed delivery of the
  same Guid to a different destination silently replaced the first — while the incoming delete two lines below already used the
  identity-aware key. The RDBMS providers add `received_at` to the dead-letter primary key in exactly that mode
  (`Wolverine.Postgresql/Schema/DeadLettersTable.cs:19-26`); Cosmos/RavenDb carry the same defect this fixes. **`_id` stays a BSON Binary
  Guid deliberately** — re-typing it to a string would throw `Cannot deserialize a 'String' from BsonType 'Binary'` on every pre-existing
  document *inside cursor deserialization*, i.e. failing whole result sets, which would take out `QueryAsync` and every
  `ReplayDeadLettersAsync` tick. Guid-facing operations go through `forEnvelopeIds`, which `$or`s in a pre-split branch (`_id` in ids
  **and** `envelopeId` missing or empty) so un-backfilled documents stay addressable; `ensureIndexesAsync` adds an `envelopeId` index and
  backfills `envelopeId` from `_id` (aggregation-pipeline update, MongoDB 4.2+); the operator-facing, **non-destructive** entry point for
  that backfill is `MigrateAsync()` (also run at startup by the storage migration) — **not** `RebuildAsync()`, which is `ClearAllAsync()`
  + `ensureIndexesAsync()` and therefore wipes the dead-letter, inbox, outbox and node collections before the backfill can see anything.
  Discard/replay/edit apply to **all** documents for the Guid, matching `DiscardAsync`, `ReplayAsync` and `EditAndReplayAsync` in
  `MessageDatabase.DeadLetterAdminService.cs:356-472`. `DeadLetterEnvelopeByIdAsync` returns the first document in `receivedAt` order.
  `receivedAt` holds the destination URI as a string, not a time, so the lowest destination string wins and the answer is the same
  on every call; upstream's lookup selects on `id` with no order (`MessageDatabase.DeadLetters.cs:9-26`) and returns
  whichever row the database reads first. Edit
  re-serializes per document so each keeps its own `Destination` (a shared blob would collapse both replays onto one inbox key).
  `ReplayDeadLettersAsync`'s three id filters are **deliberately unchanged** — they round-trip the `_id` of documents they just read, and
  repointing them at `envelopeId` would over-delete sibling destinations.
- **Write concerns pinned on the store — handle *and* transaction:** the `MongoDbMessageStore` constructor wraps its database handle with `WriteConcern.WMajority.With(journal: true)` and `ReadConcern.Majority`, independent of the consumer's `MongoClient` configuration. That handle-level pin covers the **sessionless** writes only: MongoDB discards collection/database concerns for any operation run inside a transaction — the individual writes are never acknowledged on their own, only `commitTransaction` is, and its concern resolves transaction options → session default transaction options → `MongoClientSettings`. So every transaction the library opens **restates** the pin via `MongoTransactionOptions.Durable` (see the next bullet). Consequence, deliberate: application writes **enlisted** in the handler transaction (`MongoDbUnitOfWork`, a raw `IClientSessionHandle`, saga and entity documents) commit at `w:majority, j:true` too, because a transaction has exactly one write concern. The app-facing `IMongoDatabase` registered by `UseMongoDbPersistence` is still **not** pinned — domain writes made *outside* the Wolverine transaction remain the application's choice. Two paths remain honestly unpinned and must not be overclaimed: a read-only `[Entity]` load that resolves no session (`LoadEntityFrame`'s session-less fallback) and `MongoDbSagaStoreDiagnostics`, both of which read off the unpinned app-facing handle outside any transaction.
- **One transaction-options constant, one store-side transaction funnel:** `MongoTransactionOptions.Durable`
  (`Internals/MongoTransactionOptions.cs`) is the single `TransactionOptions` every library-opened transaction carries — majority +
  journaled writes, majority reads. It is `public` for the same reason `MongoSagaOperations`/`MongoEntityOperations` are:
  the code-generated handler references it by name and compiles into the **application's** assembly, which is not on this assembly's
  `InternalsVisibleTo`. There are exactly two ways to open a transaction: store-side code goes through the private
  `MongoDbMessageStore.InTransactionAsync` funnel (`MongoDbMessageStore.cs`), and the code-generated handler transaction is emitted by
  `TransactionalFrame`. `transaction_write_concern.cs` asserts, via `CommandStartedEvent` command monitoring against a deliberately weak
  (`w:1`/`local`) client, that **every** `commitTransaction`/`startTransaction` emitted during a live host's lifetime carries the pin — so
  an unpinned transaction site fails loudly. **Decision: not configurable per host.** `MongoDbPersistenceOptions` cannot reach the frame
  (`MongoDbPersistenceFrameProvider` is `new()`-constrained by Wolverine's `InsertFirstPersistenceStrategy<T>` and the options object is
  never registered in DI), and the pin already governs every non-transactional store write, so a knob would buy no availability the store
  does not already require. Tracked in `FOLLOWUPS.md`. ⚠️ Pre-generated codegen: consumers on `TypeLoadMode.Static` **or**
  `TypeLoadMode.Auto` with checked-in `Internal/Generated` keep the option-less `StartTransaction()` until they regenerate — Auto attaches a
  pre-generated handler type by name whenever one is present and never compares it against the current frame output, so it needs the same
  regeneration as Static. The two store-side sites go through `InTransactionAsync` and are pinned in every codegen mode.
- **`INodeAgentPersistence.ClearAllAsync` is intentionally narrow (T4.4):** it clears only `wolverine_nodes` and `wolverine_node_assignments` — the operational node-state surface `INodeAgentPersistence` owns. It does not touch `wolverine_counters`, `wolverine_locks`, `wolverine_node_records`, or `wolverine_agent_restrictions`. The full system reset is `IMessageStoreAdmin.ClearAllAsync`/`RebuildAsync` (`MongoDbMessageStore.Admin.cs`), which clears all twelve system collections (`wolverine_incoming_envelopes`, `wolverine_outgoing_envelopes`, `wolverine_dead_letters`, `wolverine_nodes`, `wolverine_node_assignments`, `wolverine_node_records`, `wolverine_agent_restrictions`, `wolverine_counters`, `wolverine_locks`, `wolverine_deduplication`, `wolverine_recurring_messages`, `wolverine_control_messages`) plus every `wolverine_saga_*` collection; the test harness (`AppFixture.ClearAll()`) calls `RebuildAsync()`, not the node-level method. No behavior change — documented at the call site in `MongoDbMessageStore.NodeAgents.cs`.
- **Single unkeyed `IMongoDatabase` registration (documented consumer constraint, T4.3):** `UseMongoDbPersistence` registers exactly one
  **unkeyed** `IMongoDatabase` pointing at `databaseName` (`WolverineMongoDbExtensions.cs`). Every code-generated frame resolves it by type
  — `TransactionalFrame` (`FindVariables`, which also constructs `MongoDbUnitOfWork`), all four saga frames and all three entity frames
  (`chain.FindVariable(typeof(IMongoDatabase))`), and the provider's `CanPersist` (`persistenceService = typeof(IMongoDatabase)`). An app
  that registers its own unkeyed `IMongoDatabase` collides with this: `Microsoft.Extensions.DependencyInjection` resolves the last
  registration for a single-service request, so ordering alone decides which database the frames (and the app's own injections) resolve.
  **Decision: document, do not switch to keyed/dedicated registration** — a keyed lookup would have to thread through every frame's
  `FindVariable`/`MethodCall` resolution **plus** `MongoDbUnitOfWork`, a high-blast-radius codegen change for a rare conflict (which is why
  T4.3 depends on both D6 and T1.1 — the change is validated against saga *and* entity codegen). App workaround: don't register a competing
  unkeyed `IMongoDatabase`; reuse Wolverine's, resolve a different database via `IMongoClient.GetDatabase(...)`, or register the app's own
  under a keyed service / wrapper type. Documented in `README.md` ("The registered `IMongoDatabase`") + `FOLLOWUPS.md`.
- **Native control transport (Balanced only):** `Initialize` registers `MongoDbControlTransport` when the store is Main, the mode is
  Balanced and `Transports.NodeControlEndpoint` is null, and sets it as the node control endpoint, exactly as the RavenDb and Cosmos stores
  do. A configured endpoint (TCP, broker control queues) always wins. One document per control message in `wolverine_control_messages`,
  one-second poll per node, thirty-second expiry, TTL index as the reaper. The startup `Information` line names the endpoint and reminds
  about clock synchronization. **Deliberate divergence from RavenDb's listener, do not restore parity:** `MongoDbControlListener` filters
  its poll on `nodeId` **and** `expires > now`; `RavenDbControlListener.cs:88-92` filters on `NodeId` alone, with no expiry check at all.
  The extra predicate closes the window between a message's expiry and the TTL monitor's next sweep (up to a minute), so a stale agent
  command is never delivered late. Dropping it as redundant with the TTL index would reopen that window.
- **`MongoDbUnitOfWork` is the recommended handler write surface:** it accepts a handler parameter and threads the active `IClientSessionHandle` into every write, making it impossible to forget the session. The raw `IClientSessionHandle` pattern remains valid for repository-based handlers.
- **Transaction frame triggers broadly:** `CanApply` returns `true` for handlers whose dependency tree (or method parameters) includes `IMongoDatabase`, `IMongoClient`, `IMongoCollection<T>`, `IClientSessionHandle`, or `MongoDbUnitOfWork`.
- **DateTimeOffset stored as UTC BSON Date:** every `DateTimeOffset`/`DateTimeOffset?` property on document types is annotated with `[BsonRepresentation(BsonType.DateTime)]`. **No serializer, convention, or convention pack is ever registered process-globally** — the library does not change how the host app serializes any type. The one registry interaction it does make is narrow and additive: a per-type `BsonClassMap` id-member alignment for saga/entity types Wolverine persists whose identity member the driver would not otherwise map to `_id` (see "Identity-member alignment" below).
- **Dead-letter replay is idempotent:** if a previous replay pass crashed after re-inserting the envelope but before deleting the DLQ
  document, the next pass catches `DuplicateIncomingEnvelopeException` and continues.
  Poison letters, with no body or with a body that does not deserialize, are unflagged (not retried every tick) and left queryable.
- **Saga persistence is codegen-only:** there is no separate saga storage service. `MongoDbPersistenceFrameProvider` implements all `IPersistenceFrameProvider` saga members (Load/Insert/Update/Delete/CommitUnitOfWork). The frames run on the `TransactionalFrame` session so saga state and the outbox commit atomically. `CanApply` returns `true` for `SagaChain` — required or the provider is skipped for saga chains entirely.
- **Direct document storage:** the saga POCO is stored as a MongoDB document, no envelope wrapper. Wolverine's resolved identity member is what maps to `_id` — via the driver's own convention when the member is named `Id`/`id`/`_id` or carries `[BsonId]`, and via the library's per-type class-map alignment otherwise (see "Identity-member alignment").
- **Identity-member alignment (`MongoIdentityMapping`, F6/F7):** Wolverine resolves a document's identity member by *its* convention
  (`SagaChain.DetermineSagaIdMember`: `[SagaIdentity]` → `{TypeName}Id` → `{Name-minus-Saga}Id` → `SagaId` → `Id`); the MongoDB driver
  resolves `_id` by *its own* (`NamedIdMemberConvention`: only `Id`/`id`/`_id`, plus `[BsonId]`, inherited members included). Before 1.0.1
  nothing reconciled the two, so a saga or entity keyed on e.g. `ShipmentId` was written with a **server-generated `ObjectId` `_id`** and
  could never be loaded back — silent data corruption. `MongoIdentityMapping.EnsureIdMember` bridges them. It first asks what the driver
  *will* resolve, by walking the type's base chain most-derived-first and reading each level's registered class map, or auto-mapping a
  throwaway one (**not** a single unfrozen probe of the document type — `AutoMap` maps only a class's own declared members, so that
  reports nothing for an identity member declared on a base class, which is the shape of every upstream compliance saga). If the driver
  already resolves the same member, the helper **does nothing at all and leaves the BSON registry untouched** — that covers every
  `Id`-keyed type whether the member is declared on the type or inherited (i.e. every consumer that worked before 1.0.1, byte-identical)
  and every `[BsonId]`-annotated type. Only when the driver disagrees does it register one additive per-type `BsonClassMap` (`AutoMap()` +
  `MapIdMember(resolvedMember)`); the driver's `Freeze()` then normalizes that member's element name to `_id`, so the frames' `Eq("_id",
  …)` filters and the written documents agree. Four misconfigurations throw a precise `InvalidOperationException` instead of corrupting
  or deferring: a class map already registered for the type naming a different id member (the app owns its own maps — we only assert
  agreement); an explicit `[BsonId]` on a different member of the type itself (moving `_id` would orphan stored documents);
  an identity member declared on a **base** type, which the driver refuses to map from the subclass's map (remedy: `[BsonId]`
  on it, or register a class map for the declaring type — either fixes every subclass at once); and a **different**, base-declared member
  already occupying `_id`, which would otherwise register cleanly and then fail on the type's first write. Called at codegen time from
  every saga/entity frame constructor **and** at runtime from the `MongoSagaOperations`/`MongoEntityOperations` collection accessors — the
  runtime leg is required because `TypeLoadMode.Static` never constructs frames (`HandlerChain.cs:333-359` attaches pre-generated types
  without calling `AssembleTypes`). This is **not** the process-global serializer/convention mutation the library forswears: no
  serializer, no convention, no convention pack, and no behavior change for any type Wolverine does not persist. When Wolverine's
  convention names no member, `ResolveIdMember` takes the member the driver already maps as `_id` (`[BsonId]` on a member with a name
  of its own, or an application class map).
- **Saga types are rejected on the generic storage-action paths (LD4, F7):** a non-saga handler returning `Delete<TSaga>`,
  `IStorageAction<TSaga>`, `Store<TSaga>` or `Update<TSaga>` throws `InvalidOperationException` at codegen (host build — the guards
  sit in `DetermineDeleteFrame(Variable, …)`, `DetermineStorageActionFrame`, `DetermineStoreFrame` and `DetermineStorageUpdateFrame`,
  which Wolverine reaches eagerly from `HandlerGraph.Compile` → `SideEffectPolicy`). Nothing upstream guards this (`Delete.cs:22-26`,
  `Store.cs:22-26`, `Update.cs:22-31`, `IStorageAction.cs:23-34`, `Storage.cs:110-127` are all gated only by `CanPersist`, which this
  provider hardcodes `true`). Before 1.0.1 the delete and storage-action returns silently targeted the un-prefixed **entity** collection
  (`orderfulfillmentsaga`) instead of `wolverine_saga_orderfulfillmentsaga`, with no `Saga.Version` guard. `Store<TSaga>` and
  `Update<TSaga>` reached the saga chain's version-guarded `UpdateSagaFrame`, which never inserts and has no version read to compare
  against, so they threw `SagaConcurrencyException` on every delivery. `DetermineStorageUpdateFrame` is overridden for this reason: its
  upstream default delegates to `DetermineUpdateFrame`, which `SagaChain` still needs for sagas (`IPersistenceFrameProvider.cs:104-128`).
  Routing these returns to the saga frames, or to an unguarded upsert, was rejected: without a `SagaChain` there is no captured
  `oldVersion`, so it would trade a visible bug for silent OCC corruption. Sagas are changed from a saga handler and completed there with
  `MarkCompleted()`. Cosmos and RavenDb accept these returns for sagas as unguarded writes (a blind upsert or `StoreAsync`, and an
  unconditional delete); this provider refuses them because such a write would bypass `Saga.Version`.
- **Native id type:** `DetermineSagaIdType` resolves the saga's identity-member type (`Guid`/`string`/`int`/`long`) via `SagaChain.DetermineSagaIdMember`. Cosmos/RavenDb are string-only; this provider stores every type natively.
- **`Saga.Version` optimistic concurrency (insert/update diverge):** insert (`InsertSagaFrame`) is unguarded and stamps `Version = 1` via
  `InsertOneAsync`. Update (`UpdateSagaFrame`) captures `oldVersion`, sets `Version = oldVersion + 1`, then `ReplaceOneAsync` with filter
  `(_id, oldVersion)`, `IsUpsert = false`; throws `SagaConcurrencyException` when `ModifiedCount == 0`. The new version is written into the
  POCO before the replace because MongoDB stores the saga directly (unlike RDBMS providers). Completion delete is unguarded (matches
  Wolverine's lightweight SQL provider `DatabaseSagaSchema`). Cosmos guards the update with an ETag (`IfMatchEtag`) and RavenDb enables
  optimistic concurrency on a saga chain's session; this
  provider's version guard is the same idea and matches the Marten/EF/lightweight-SQL approach.
- **One collection per saga type:** `wolverine_saga_<lowercased-type-name>` (e.g. `wolverine_saga_orderfulfillmentsaga`). Idiomatic MongoDB — no cross-type `_id` collision. `ClearAllAsync`/`RebuildAsync` drop every collection matching the `wolverine_saga_` prefix. **Uniqueness precondition:** the name comes from `Type.Name`, so it is namespace-blind, generic-argument-blind and case-folded — two saga types with the same simple name would share a collection. `MongoConstants.SagaCollectionName` stays the pure default function; `MongoCollectionNaming.ResolveSaga`/`ClaimSaga` is the resolution point that layers mappings and collision detection over it, and library code never calls `MongoConstants` directly.
- **Saga chains commit on every branch and flush once:** on the start and saga-exists branches the commit+flush flows through
  `CommitUnitOfWorkFrame`, which `SagaChain` inlines after the saga write. Core emits no such frame on the `NotFound` branch
  (`SagaChain.cs:398-405`), so `ApplyTransactionSupport` also gives saga chains a commit-only `CommitMongoTransactionFrame`
  postprocessor. It commits the session writes and outbox rows of a `NotFound` handler, and its `IsInTransaction` guard makes it a
  no-op where the transaction is already committed. It emits no flush, because a second flush trips
  `MultiFlushMode.AssertOnMultiples`; the pipeline flushes after the handler returns. **Deliberate divergence from Cosmos/RavenDb**,
  which add no postprocessor to saga chains (`chain is not SagaChain`): do not restore that parity, or `NotFound` writes are lost.
- **`MultipleHandlerBehavior.Separated` for saga + non-saga co-handlers:** a `SagaChain` calls `Handlers.Clear()`, silently dropping co-registered non-saga handlers. When a saga and a projector consume the same message, set `opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated` so each runs independently. Required in the demo.
- **`CanPersist` is unconditional `true` (T1.1):** matching Cosmos/RavenDb, the provider now advertises persistence support for every entity type, not just `Saga` subclasses — required because `[Entity]` parameter loads key on `CanPersist(parameterType)`. The saga-vs-entity distinction moved entirely into the frame factories (see Entity Persistence Implementation above); `CanPersist` no longer gates it. `persistenceService` stays `typeof(IMongoDatabase)`.
- **Entity write semantics: upsert-only, no OCC (T1.1, D6 LD2):** `Insert<T>`/`Update<T>`/`Store<T>` all compile to the same `ReplaceOneAsync(..., IsUpsert = true)` (`MongoUpsertEntityFrame`) — entities carry no `Saga.Version`-style guard, so writes are last-write-wins, matching Cosmos's `CosmosDbUpsertFrame`. `Delete<T>` removes by id (`MongoDeleteEntityByVariableFrame`). App-level optimistic concurrency remains available via the repository pattern (a hand-guarded `ReplaceOneAsync` filter), the same path the demo's `OrderRepository` uses for the `Order` aggregate.
- **Entity collection naming + id extraction (T1.1, D6 LD3):** `MongoConstants.EntityCollectionName(Type) => type.Name.ToLowerInvariant()` —
  deliberately **un-prefixed** (unlike `wolverine_saga_*`) because entity collections hold application data, not Wolverine system state;
  `ClearAllAsync`/`RebuildAsync`'s `wolverine_saga_` sweep never touches them. The entity's `_id` value is extracted generically via
  `BsonClassMap.LookupClassMap(typeof(T)).IdMemberMap` (`MongoEntityOperations.idOf`) — not Cosmos's `entity.ToString()` coercion. Since F7
  every entity operation obtains its collection through one private `entityCollection<T>` accessor that calls
  `MongoIdentityMapping.EnsureIdMember` first, so the member `idOf` reads **is** Wolverine's resolved identity member and the `[Entity]`
  load's `Eq("_id", …)` filter keys the same one (see "Identity-member alignment"). `idOf` itself is unchanged; its "no mapped _id member"
  throw is now a backstop — alignment fails loudly first. **Uniqueness precondition:** as for sagas, `Type.Name` carries no namespace, no
  generic arguments and no case, and entity names are additionally un-prefixed, so they share the *application's* collection namespace too.
  `MongoConstants.EntityCollectionName` stays the pure default function; `MongoCollectionNaming.ResolveEntity`/`ClaimEntity` is the
  resolution point (see the next bullet).
- **Collection-name collisions are refused, never auto-resolved:** `MongoCollectionNaming` is the single resolution point for "which
  collection does this type live in", and `MongoDbCollectionNamePolicy` (an `IHandlerPolicy`) claims one per persisted type. Defaults are
  byte-identical — `MongoConstants.SagaCollectionName`/`EntityCollectionName` are untouched, so no existing collection is renamed and no
  data is migrated. Two different Wolverine-persisted types resolving to one collection throws an `InvalidOperationException` naming both
  full type names, the collection, the database and the exact mapping call; auto-resolving (e.g. falling back to `FullName` for the
  "second" type) was rejected because which type is second depends on discovery order, so it would be a non-deterministic silent rename.
  **Hook point:** `WolverineRuntime.StartAsync` calls `Handlers.Compile(Options, _container)` (`WolverineRuntime.HostService.cs:224`)
  before `startMessagingTransportsAsync()`, and `HandlerGraph.Compile` runs every `IHandlerPolicy` (`HandlerGraph.cs:480`) — so the check
  fires before any listener starts, and in `TypeLoadMode.Static` too (`Compile` is unconditional; only frame *constructors* are skipped),
  which is the gap that forces `MongoIdentityMapping` to duplicate itself in the runtime accessors. An `IHostedService` (Cosmos's
  `CosmosDbSagaSerializationValidator` precedent) runs strictly later, after transports are live. The runtime accessors claim too, as
  defence in depth for any discovery shape the policy's walk misses — but only the policy fails the operator's deploy; an accessor throw
  happens inside an open transaction, mid-handler, which Wolverine's retry/DLQ policy would turn into a message-delivery incident.
  **Escape hatch:** `MongoDbPersistenceOptions.MapSagaCollection`/`MapEntityCollection`. Saga mappings must keep the `wolverine_saga_`
  prefix because `MongoDbMessageStore.Admin.cs`'s sweep is prefix-coupled (both sides now share
  `MongoCollectionNaming.IsSagaCollectionName`, so they cannot drift); entity mappings are barred from that prefix and from the twelve
  system collection names. A mapping is also refused for an open generic type (mappings match the exact `Type`), for a
  name whose `<database>.<collection>` namespace exceeds 255 UTF-8 bytes (checked in `ApplyMappings`, where the database name is known),
  and for the lowercase `system.` prefix (the server accepts `System.`, so the check is case-sensitive). Like upstream RDBMS — which
  registers a `SagaTableDefinition` with the user's table name and reads it back on
  the runtime path (`MessageDatabase.RegisterSagaDefinition` and `SagaDefinitionFor`, `MessageDatabase.cs:702-715`) — the mapping here is
  honoured by the frames, `MongoDbSagaStoreDiagnostics` and the admin sweep alike. **Process-global state, scoped by database:** both the
  mapping map and the claim registry are `static` (the runtime accessors are `static` and receive only an `IMongoDatabase`; threading
  options through them would break the `public static` `MongoSagaOperations`/`MongoEntityOperations` signatures pre-generated deployments
  compiled against). Both dictionaries are keyed by **database name**, so two in-process hosts on different databases never interact; two
  on the *same* database must agree, which they must anyway since they share the physical collections. Re-applying an identical mapping
  set and re-claiming an already-owned collection are lock-free no-ops (a snapshot probe and a `ConcurrentDictionary` lookup
  respectively), so repeated and concurrent host construction — the compliance suites, the two-host multinode fixtures — costs one
  dictionary probe; genuine disagreement throws. **`ApplyMappings` is all-or-nothing:** the mapping registry is an immutable snapshot
  swapped under a configuration-time lock only after the whole set has validated, so a rejected set is never published — publishing first
  and validating after would have redirected an *already running*, unmapped host away from the collection it had been writing all along,
  orphaning those documents with no exception on that host. The runtime `resolve` path never takes the lock. The first claim of each
  collection does, and resolves again under it: `ApplyMappings` checks the claims and publishes in one step under that lock, so a claim
  of the default name cannot land between the check and the publication and leave the type split across two collections. Note the limit of
  "disagreement": a host that configures **no** mapping is indistinguishable from one mapped to the default, so it silently inherits
  another host's mapping rather than clashing with it (the reverse order — default actually resolved first, mapping applied second — does
  throw). **Two narrower new refusals**, both silently destructive before: an entity type whose *default* name lands inside
  `wolverine_saga_` (dropped by every `RebuildAsync`) or on a system collection name. **Explicit non-goals:** an overlap with a collection
  the application's own repositories own (`GetCollection<T>("orders")`) is invisible to a handler-graph walk — documented in README,
  `MapEntityCollection` is the remedy; and two `IMongoClient`s on different clusters sharing a database name are treated as one namespace.
- **`ISagaStoreDiagnostics` registered unconditionally (T2.1):** `UseMongoDbPersistence` always registers `MongoDbSagaStoreDiagnostics` as a singleton — no opt-in flag, matching how RavenDb registers its implementation. The Wolverine runtime's diagnostics aggregator tolerates zero or multiple registered implementations, so unconditional registration is safe even in a mixed-provider app.
- **Diagnostics reaches internal Wolverine members via reflection, not direct calls (T2.1):** `MongoDbSagaStoreDiagnostics` needs
  `SagaDescriptorBuilder.Build`, `WolverineOptions.HandlerGraph`, and `HandlerGraph.Container` — all `internal` to Wolverine core. Because
  this provider ships as an **external** NuGet package (not on Wolverine's `[InternalsVisibleTo]` list, unlike the in-repo RavenDb/Marten/EF
  Core/RDBMS providers), it bridges each member through isolated, cached, non-throwing reflection, the class remarks carrying one
  `TODO(upstream)` marker that covers all three. When contributed upstream into the Wolverine repo, add `Wolverine.MongoDB` to
  `[InternalsVisibleTo]` and collapse each bridge to the direct member access every sibling provider uses.
- **Multinode leadership compliance un-gated, and now run twice (T4.5, 2026-07-05):** the upstream `LeadershipElectionCompliance` suite
  was compile-gated behind `#if RUN_MULTINODE` because earlier WolverineFx releases required the lowest-numbered surviving node to win a
  leadership-claim race our `w:majority` lock couldn't guarantee. WolverineFx 6.9.0 reworked those facts around the "any healthy node
  leads" model this provider already implements. Verified 5× consecutive green on net9.0 **and** net10.0 (10/10 runs, 17/17 facts each)
  over a TCP control endpoint, which is the transport that claim was earned on; the `#if` guard was removed and
  `[Trait("Category","multinode")]` now routes the suite into CI's existing multinode step with no `ci.yml` change. **Two classes run the
  battery, split by which assertion each transport can gate.** `leadership_election_compliance.cs` configures `UseTcpForControlEndpoint()`
  and runs all 23 specs. `control_queue_leadership_election_compliance.cs` configures no control endpoint, so `MongoDbControlTransport`
  self-registers, and runs 22 of them: the same pairing RavenDb ships (`RavenDbTests.LeaderElection/leadership_election_compliance.cs` on
  TCP, `control_queue_leadership_election_compliance.cs` on its native control queue). The excluded fact is
  `singular_agent_is_only_running_on_one`, which waits until at least one host reports `simple://` and then asserts immediately that
  exactly one does, with no settling time. Over a polled control transport a new leader can re-drive a start the previous leader already
  dispatched, because the destination writes its assignment document only after starting the agent (`NodeAgentController.StartAgentAsync`)
  and the outgoing leader's suppression ledger is in-memory. A newly elected leader holds back such bare first-time placements for
  `Durability.LeaderTakeoverHoldEvaluations` evaluations (default 1) while another node runs agents (GH-4897,
  `holdUnplacedAgentsAfterTakeover`), which narrows the window but does not close it: a start that takes longer than the hold to surface
  as an assignment document is placed again, a polled transport makes that more likely, and the orphans of a stale node are never held.
  The fact is not `virtual`, so CI's multinode step excludes it by
  fully-qualified name for that one class (`ci.yml`), so renaming the class means editing that filter too. Coverage is intact on both
  sides: instantaneous exclusivity stays gated on TCP, where `simple://` appears in no other fact, and the native transport gates the
  convergent form of the same race, `every_agent_runs_exactly_once_after_the_leader_dies_with_its_starts_in_flight`, along with the other
  21.
- **Pre-1.0 hardening backlog — four dated document/defer decisions (T4.6, 2026-07-05):** no behavior changed; each is tracked in `FOLLOWUPS.md` with rationale and an extension point if revisited.
  - **Node-number reuse:** the node-number counter (`PersistAsync` in `MongoDbMessageStore.NodeAgents.cs`) is a pure monotonic increment
    that never reuses a freed slot, and `ReregisterNodeAsync` raises it with `$max` to the number it restores, so a storage reset cannot
    reissue that number. Acceptable — node numbers are short-lived coordination identifiers, not long-lived keys. If revisited post-1.0:
    track the lowest free slot instead of redesigning allocation. ⚠️ **Monotonicity is now load-bearing:** the two-tick dead-node ownership
    release (see the dead-node bullet above) relies on "a number issued after the previous tick cannot appear in the previous tick's dead
    set". Reusing freed slots would invalidate step 4 of that soundness argument — re-derive it (step 3's read-ordering argument survives
    alone, but the total-interval guarantee does not) before changing allocation.
  - **Index migration (post-1.0, document/defer — see `FOLLOWUPS.md`):** the hardening pass added compound indexes
    (`ensureIndexesAsync` in `MongoDbMessageStore.Admin.cs`), and the outgoing `destination`/`deliverBy` single-field indexes
    are no longer created because no query uses them. `ensureIndexesAsync` only creates indexes (plus the one-off dead-letter `envelopeId`
    backfill), so
    deployments created earlier keep the superseded ones. Harmless (old indexes stay valid); the remedy is a manual `dropIndex`.
    `RebuildAsync` does not drop them: `ClearAllAsync` empties the system collections with `DeleteMany`, which keeps indexes.
    Add an explicit `Admin.MigrateAsync()` drop step only if a concrete need arises.
  - **Lease fencing token (epoch):** the lock document (`MongoDbMessageStore.Locking.cs`) has no fencing token; not needed for store-only leader work since the 75%-lease margin already mitigates the internal stale-leadership window. Track as a future hardening item only if leader-scoped **external** side effects (writes outside this store needing stale-epoch rejection) become common.
  - **Saga-specific indexes:** saga collections (`wolverine_saga_*`) have only the implicit `_id` index; the current access pattern
    (load/insert/update/delete by `_id`) doesn't need more. `ensureIndexesAsync`/`RebuildAsync` (`MongoDbMessageStore.Admin.cs`) is the
    extension point when a concrete query pattern (e.g. filtering by status) demands secondary indexes.

- **Retry rescheduling never revives a Handled row (GH-4216):** `reschedulableFilter` (`_id` and `Status != Handled`) guards
  `ScheduleExecutionAsync` and `RescheduleExistingEnvelopeForRetryAsync`. A handled document records that the message completed,
  so a retry booked after it is discarded. When the guarded update matches nothing, `RescheduleExistingEnvelopeForRetryAsync`
  inserts the envelope as Scheduled. A duplicate key on that insert triggers one more guarded update. For the rows it does move,
  `schedulingUpdate` `$unset`s `keepUntil`, because the TTL index on it is not status-gated (unlike the RDBMS
  `where status='Handled'` sweep). It also rewrites `body`/`messageType`/`receivedAt` from the live envelope when that envelope
  has a payload, because a retry adds headers after the document was stored. Identity (`_id`, `envelopeId`) and the release to
  `AnyNode` are unchanged.
- **Marking handled releases the owner (GH-4739):** `MarkIncomingEnvelopeAsHandledAsync` sets `OwnerId` to `AnyNode` together with
  `keepUntil`. Recovery reads only `Incoming` rows, so a handled marker holds no owner, the same as `Envelope.ForPersistedHandled`.
  An owned marker would keep its node number in the dead-node sweep. `IsHandledAsync` matches the inbox identity and
  `Status == Handled`, so a Scheduled or Incoming row is not handled.
- **Dead-letter header filters run in memory:** headers exist only inside the serialized envelope `body`. A query with a header
  filter reads every document that matches the rest of the query through a cursor, in `(sentAt, _id)` order, and checks each one
  with `MatchesHeaders`. It keeps only the requested page, and `TotalCount` counts the header matches. Discard and replay collect
  the matching `_id`s and act on them in batches of 1000. Each batch filter repeats the rest of the query, so a document that
  stopped matching after the read is left alone. A body-less letter never matches. A compound index on `sentAt, _id` serves the
  order, and the `_id` tie-break keeps consecutive pages from repeating or skipping a letter. A page size of zero or less reads
  every match.
- **Dead-letter time range follows `RangeOn`:** `MoveToDeadLetterStorageAsync` writes `failedAt`. A range with
  `RangeOn = FailedAt` filters on it and uses `sentAt` for a letter that has no `failedAt` element, the same fallback as the
  RDBMS `coalesce(failed_at, sent_at)`. `SummarizeAllAsync` takes a bare `TimeRange` and keeps filtering on `sentAt`.
- **Scheduled-message queries carry saga id and tenant:** both live only in the serialized envelope, so each summary reads them from
  its body (`ReadEnvelopeIdentity`). A query that names a saga id goes through core's `ScheduledMessageSagaFilter`, which reads
  every match of the other criteria unpaged and then filters and pages in memory. `CancelAsync` by saga id resolves the ids first
  and returns when the saga has nothing scheduled, because an empty id list would mean no id filter. The order is
  `executionTime` alone, so the `{status, executionTime}` index serves it, and a page size of zero or less is unpaged.
- **`IsCatchAll => true`:** `CanPersist` claims every type, so the provider must sort after selective providers (EF Core) in `OrderedPersistenceProviders`; without the flag whichever `UseXxx` ran last (all register via `InsertFirstPersistenceStrategy`) won every entity.
- **Outbox batch overload is all-or-nothing:** one unordered `BulkWrite` of `ReplaceOne{IsUpsert}` models inside `InTransactionAsync`; `WasPersistedInOutbox` is set only after the commit (both overloads set it only after success). Matches the RDBMS explicit-transaction + rollback and Cosmos `TransactionalBatch` expectations.
- **`[All]`/`[FirstOrDefault]`/`[Queryable]` are plain reads of the type's collection** (`EntityQueryFrames.cs`), resolving the session non-forcingly like `LoadEntityFrame`; a `Saga` type reads `wolverine_saga_*` (reads carry no version guard, so this is safe where LD4 rejects saga *writes*).
  Under `AutoApplyTransactions`, core gives a chain whose only store access is an `[All]` or `[Entity]` read a transaction
  (GH-4717). `[NonTransactional]` opts out, and only then does the read run session-less.
  These reads never filter on `_id`, so they align through `MongoIdentityMapping.EnsureIdMemberIfAny`, which accepts a type with
  no identity member (a singleton settings document, read with `[BsonIgnoreExtraElements]`).
- **Logical deduplication: sessionless claim, core-owned release.** Core inserts the claim frame at `Middleware[0]`, before the
  session exists, so the claim is an `_id`-unique insert of its own and a duplicate key never aborts a handler transaction. Core
  owns the release: `ReleaseDeduplicationIdOnFailureFrame` (GH-4180) calls `IMessageDeduplicator.ReleaseAsync` once, after the
  rollback. GH-4505 gives that frame to every chain whose claim `IMessageDeduplicator` wrote, which is every chain whose provider
  supplies no `TransactionalDeduplication`. This provider supplies none, so the generated source of a transactional chain contains
  exactly one release call. `TransactionalFrame` emits none, and nothing reads the claim frame by reflection.
  - **Envelope-aware claim.** `MongoDbDeduplicationStore` also implements `IEnvelopeAwareDeduplicationStore`. The overload
    `TryClaimAsync(id, envelopeId, expires)` stores the envelope id in an optional `envelopeId` element. The envelope that holds a
    claim can take it over again, so an envelope recovered after its node died is not refused as a duplicate of its own stranded
    claim. Another envelope, or a claim stored without an envelope id, is still refused. Anyone can take over a claim whose stored
    `expires` has passed. A claim is one conditional upsert on `_id`: it inserts a missing claim, takes over a takeable one, and
    collides on `_id` against a held one. Two late-comers cannot both win, and a claim the reaper deletes mid-attempt is not
    refused.
  - **Claim lookup.** `IDeduplicationClaimLookup.IsClaimedAsync` counts a claim only while its `expires` lies in the future. An
    expired claim is reported as not held, and a claim attempt would take it over, so the two answers agree.
  - **Both modes, one store.** `CompareByHash` and `CompareByString` both select this store. The modes exist so that an RDBMS
    collation does not decide which ids are equal. A collection `_id` without a collation compares byte for byte.
    `deduplication_store_compliance` hosts upstream's suite under both modes.
- **Recurring messages mirror `RdbmsRecurringMessageStore` member for member;** the paused-trigger refusal is the update predicate itself (an upsert whose `paused == false` filter misses turns into a duplicate-key insert). Main store only.
- **Node-record pruning and the orphan sweep are provider-implemented:** upstream applies `NodeRecordRetention`/`NodeRecordPruningPeriod`/`NodeEventRecordExpirationTime` and the `OrphanedMessage*` settings only in the RDBMS `DurabilityAgent`; `MongoDbDurabilityAgent` runs its own loops for them (pruning for the Main store, first pass after `min(period, 1 min)`; the sweep in Balanced mode only). The 14-day node-record TTL index stays as a backstop.

### Parity Capabilities — Non-Goals

Four RDBMS/Marten-only Wolverine capabilities are deliberately **not implemented**, matching the two closest document-store analogues, Cosmos and RavenDb, which also defer all four. Each is already at its correctly-deferred default; no code exists to remove. See `docs/superpowers/plans/2026-06-21-parity-non-goals.md` for the full contract-by-contract writeup.

- **Multi-tenancy (non-goal).** `MongoDbMessageStore.TenantIds` stays `new()` (always empty) and the provider does not implement `ITenantedMessageSource`. Real Wolverine multi-tenancy is connection-string-based (one `IMessageStore` per tenant database) — a significant architectural investment that Cosmos and RavenDb also skip. **App-level workaround:** route on a tenant-ID field in the message payload, or register a separate Wolverine host (with its own `IMongoDatabase`) per tenant.
- **Durable listeners (non-goal for now).** `MongoDbMessageStore.Listeners` stays `NullListenerStore.Instance`, matching Cosmos/RavenDb's "follow-up" state. Durable listener persistence only matters when `DurabilitySettings.EnableDynamicListeners` is opted into (not the default), and no consumer has asked for it. **Optional follow-up shape**, if demand appears: a `wolverine_listeners` collection with a `{ uri: string }` document and a unique index on `uri`, upserted via `ReplaceOneAsync(IsUpsert=true)`; gate construction on `EnableDynamicListeners && Role==Main` exactly like `RdbmsListenerStore`, otherwise keep returning `NullListenerStore.Instance`.
- **Query-spec frames (non-goal).** `TryBuildFetchSpecificationFrame` is not overridden, so it uses `IPersistenceFrameProvider`'s default (`false`). This is a Marten/EF Core-specific concept for compile-time query objects (`ICompiledQuery<,>`, EF's `IQueryPlan<,>`) with no MongoDB analogue. Cosmos, RavenDb, and Polecat all leave it at the default too.
- **Soft-delete (non-goal).** `DetermineFrameToNullOutMaybeSoftDeleted` returns `[]`. Only Marten implements this (a `SetVariableToNullIfSoftDeletedFrame` reading Marten-specific document metadata); EF Core, Polecat, Cosmos, and RavenDb all return `[]` too. Implementing it would mean prescribing an `IsDeleted`-style field convention across every entity type. **App-level workaround:** `[Entity(MaybeSoftDeleted = false)]` plus a manual check in the handler, or an explicit `is_deleted` filter on the load query.

---

## Build & Test

```bash
# Build library only (no Wolverine source clone needed)
dotnet build src/Wolverine.MongoDB/Wolverine.MongoDB.csproj

# Build + test (compliance tests project-ref the Wolverine submodule at external/wolverine)
# Initialise it first: git submodule update --init   (or clone with --recursive)
# Override the path if needed: WOLVERINE_SOURCE env var or -p:WolverineSourcePath=...
dotnet test --project src/Wolverine.MongoDB.Tests/Wolverine.MongoDB.Tests.csproj

# Run only multinode tests (requires Docker, heavier setup — two in-proc Balanced hosts)
dotnet test --project src/Wolverine.MongoDB.Tests/Wolverine.MongoDB.Tests.csproj --filter-trait "Category=multinode"

# Pack for NuGet (declares WolverineFx package dependency)
dotnet pack src/Wolverine.MongoDB/Wolverine.MongoDB.csproj -c Release -p:UseWolverineSource=false
```

Tests use Testcontainers (auto-starts MongoDB replica set). Docker Desktop required. The test project is an xUnit **v3** host on
Microsoft.Testing.Platform (`xunit.v3` 4.0.3, `OutputType=Exe`, `UseMicrosoftTestingPlatformRunner`). The repo-root `global.json`
selects the MTP runner for `dotnet test`. `demo/global.json` selects VSTest for the demo, which stays on xUnit 2. The
leadership-election compliance specs are Bobcat specifications, so the test project references `Bobcat.Xunit` and
`Bobcat.Generators` and both subclasses carry `[BobcatFeature]`. Tests use `ValueTask` `IAsyncLifetime`, and every CT-accepting
call passes `TestContext.Current.CancellationToken` (the xUnit1051 analyzer is an error under `TreatWarningsAsErrors`).
`GitHubActionsTestLogger` stays on 2.4.1. It is a VSTest logger that MTP does not load, and 3.x does not compile next to the MTP 2.x
that xunit.v3 4.x carries (CS1705). A nested worktree under the main checkout still picks up a
parent `Directory.Build.rsp` if one exists; verify audit-clean restores with `-noAutoResponse`.

**CI:** the `library` job checks out with `submodules: recursive` (the Wolverine source is the
`external/wolverine` submodule, pinned to the `V6.65.1` commit; keep the pin in sync with
`WolverineFx` in `Directory.Packages.props`), runs the compliance suite in two steps
(`--filter-not-trait "Category=multinode"`, then `--filter-trait "Category=multinode"` with `--filter-not-method` naming the one
fact `ci.yml` excludes, see the leadership bullet above), then packs the library at version `0.0.0-ci`.
The `demo` job downloads that nupkg and runs the end-to-end integration tests against it, so
every PR exercises the freshly built package.

---

## Versioning & Release

- Version in `Directory.Build.props` (set in the gate-2 release PR before tagging)
- Versioning follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html); per `CHANGELOG.md`, the major version tracks Wolverine's major version
- The publish workflow extracts version from the git tag (`-p:Version`), so the tag is the source of truth

**Release flow (via the `release` agent):**
1. Invoke the release agent with intent, e.g. "cut the next beta" or "release 0.1.0-beta.6".
2. Approve the proposed version (gate 1).
3. Review and merge the CHANGELOG + version-bump PR it opens (gate 2).
4. The agent tags `main`, the `publish.yml` workflow packs + pushes to NuGet and
   creates the GitHub Release from the CHANGELOG section, and the agent verifies
   NuGet + the GitHub Release before reporting.

The **git tag is the version source of truth** for the pack. `Directory.Build.props`
is bumped in the gate-2 PR *before* tagging, so the tagged commit already matches —
there is no post-publish auto-bump PR.

Day-to-day, add notes under `## [Unreleased]` in `CHANGELOG.md` as you merge work.

**Work that lands as several PRs** (for example one PR per issue) keeps every Markdown change out of the fix PRs: `CHANGELOG.md`,
`CLAUDE.md`, `FOLLOWUPS.md`, `README.md` and `demo/CLAUDE.md`. Collect those changes in one separate docs PR that names the fix PRs
and merges after them. The fix PRs then change only code, tests and workflows, so they share no file that every PR edits, and they
merge in any order without conflicts.

⚠️ **Always tag a commit on main** — the workflow runs from the tagged commit, so
that commit must contain the latest workflow file and the matching CHANGELOG section.

---

## Important Constraints

- `IMongoDatabase` does NOT auto-enlist in the transaction. Prefer `MongoDbUnitOfWork` as a handler parameter; alternatively, accept `IClientSessionHandle` and pass it to every MongoDB write for atomicity.
- The test project depends on `WolverineFx.ComplianceTests` which is not on NuGet — requires local Wolverine source clone. CI resolves this by checking out the Wolverine source at the pinned tag.
- `Wolverine.MongoDB.Tests` uses `UseWolverineSource` MSBuild property to switch between project-ref (local dev) and package-ref (CI/pack).
- `DurabilityMode.Balanced` is supported with no extra configuration; the native `mongocontrol` transport is registered unless another control endpoint was configured. Node clocks must be synchronized.
