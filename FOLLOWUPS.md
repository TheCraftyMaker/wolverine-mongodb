# Follow-ups

Known limitations and deferred work, captured so nothing is silently dropped.
Promote to GitHub issues before the first public release.

## Deferred from the collection-naming collision guard

- **Alias-style disambiguation for generic and nested types — deferred, opt-in at best.**
  Wolverine's own RDBMS saga storage sanitizes both axes
  (`external/wolverine/src/Persistence/Wolverine.RDBMS/Sagas/SagaTableDefinition.cs:33-49`, "stolen
  from Marten"): a closed generic gets its arguments folded into the alias, and a nested type is
  prefixed with its declaring type. Adopting that as the Wolverine.MongoDB default would give
  `Box<int>` and `Box<string>` distinct collections with no explicit mapping — but it would also
  **rename** the collection of every closed-generic and nested persisted type that works fine
  today (a lone `[Entity] Box<int>` currently writes to `` box`1 ``). That is exactly the silent
  migration the collision guard was designed to avoid, so it was rejected as the default. If it is
  ever wanted it must ship as an explicit opt-in (`UseTypeAliasCollectionNames()`) or in a major
  version with a migration note. Until then the startup guard plus `MapEntityCollection` /
  `MapSagaCollection` is the remedy.

- **App-owned collection overlap is out of the guard's reach.** `MongoDbCollectionNamePolicy` walks
  the handler graph, so it sees only the types Wolverine persists. An application repository's own
  `IMongoDatabase.GetCollection<T>("orders")` literal is not in the graph, and neither is the
  likelier variant — an app that already stores `Order` in `"orders"` or `"Order"` and then adds an
  `[Entity] Order` that resolves to the *separate* collection `order`, producing a split-brain copy
  rather than an overwrite. Documented in README (the entity "Collection naming" bullet);
  `MapEntityCollection` is the remedy. Revisit only if a startup "these Wolverine collections
  already exist and were not created by us" probe is ever wanted — note it would have to be
  advisory, since a legitimate redeploy also finds existing collections.

- **Two clusters, one database name, one process.** `MongoCollectionNaming` keys its mapping and
  claim registries by database *name*, not by cluster. Two `IMongoClient`s pointed at different
  servers that happen to share a database name are therefore treated as one naming namespace in a
  single process. Accepted: the alternative (keying on the cluster's server description) is
  unstable across reconnects and replica-set topology changes, and the failure mode is a
  false-positive throw with an actionable message, not corruption.

- **Diagnostics short-name index is first-writer-wins.** `MongoDbSagaStoreDiagnostics` indexes saga
  types by both `FullName` and short `Name` with `TryAdd`, so with two same-short-named sagas —
  which the mapping API now makes legitimately possible — short-name `ReadSagaAsync` /
  `ListSagaInstancesAsync` lookups answer for whichever type the handler graph enumerated first.
  `FullName` lookups stay correct. Deliberately left alone: the lines are byte-identical to
  `RavenDbSagaStoreDiagnostics`, i.e. upstream-parity behaviour on a read-only tooling surface.
  Revisit if saga-explorer tooling reports it.

## Deferred from the post-review hardening pass

- **Per-host configurability of the transaction write concern — document/defer.** Every
  transaction the library opens carries the single constant `MongoTransactionOptions.Durable`
  (majority + journaled writes, majority reads); there is no per-host override. **Why deferred:**
  `MongoDbPersistenceOptions` cannot reach the code-generated frame — upstream
  `GenerationRulesExtensions.InsertFirstPersistenceStrategy<T>()` is `new()`-constrained and
  `MongoDbPersistenceFrameProvider` declares no constructor, and the options instance created in
  `UseMongoDbPersistence` is captured only in the `IMessageStore` factory closure, never
  registered in DI. A frame-level override would inject a new dependency into *every* generated
  handler class — the same high-blast-radius codegen change that produced the T4.3
  "document, don't switch to keyed registration" decision. **Why it is safe to defer:** the pin
  imposes no new availability floor. The store's database handle is already pinned, so every
  non-transactional inbox/outbox/recovery write already requires majority; a cluster that cannot
  satisfy it already cannot serve this store. **Extension point if revisited:** register
  `MongoDbPersistenceOptions` as a singleton in `UseMongoDbPersistence` and resolve it in
  `TransactionalFrame.FindVariables`, or set `ClientSessionOptions.DefaultTransactionOptions` at
  `StartSessionAsync` (which would also cover any transaction an application starts on the same
  session — deliberately not a guarantee this library makes silently today).

- **Commit-result ambiguity on the code-generated transaction — deferred hardening.**
  `CommitMongoTransactionFrame` (`TransactionalFrame.cs`) emits a bare `CommitTransactionAsync`
  with no `UnknownTransactionCommitResult` retry and no `maxCommitTime`, unlike the two
  store-side sites which get the driver's transparent retry through `WithTransactionAsync`. A
  commit that succeeded server-side but errored client-side is caught by the frame's try/catch,
  rolled back (a no-op once the driver has marked it committed) and rethrown, so Wolverine
  retries or dead-letters a message whose saga/entity write and inbox `Handled` marker already
  committed. Raising the transaction's write concern to `w:majority, j:true` makes that window
  *more frequent*; it does not create it (it exists at `w:1` too). **Fix shape if taken:** retry
  the commit on the `UnknownTransactionCommitResult` error label, or set an explicit
  `maxCommitTime` with a documented policy. Needs its own test.

- **`INodeAgentPersistence.ClearAllAsync` scope — resolved (T4.4, 2026-07-05: documented as
  intentionally narrow).** It clears only the node and assignment collections
  (`MongoDbMessageStore.NodeAgents.cs`) — the operational surface `INodeAgentPersistence`
  owns. It does **not** clear the counter, locks, node-records, or agent-restriction
  collections. `IMessageStoreAdmin.RebuildAsync`/`ClearAllAsync`
  (`MongoDbMessageStore.Admin.cs`) is the full system reset: it clears all twelve system
  collections plus every `wolverine_saga_*` collection, and is what the test harness
  (`AppFixture.ClearAll()` → `RebuildAsync()`) actually calls. No code change; the
  boundary is now documented at the `ClearAllAsync` call site.

- **Node-number reuse — decision (T4.6, 2026-07-05: document/defer).** The counter
  (`wolverine_counters` / `node_number`, `PersistAsync` in `MongoDbMessageStore.NodeAgents.cs`) is a pure
  monotonic increment; once a node deregisters, its slot is freed from `wolverine_nodes` but the
  counter value never decreases, so the next registering node gets `count + 1`, not the freed
  slot. **Decision: acceptable, deferred post-1.0.** Node numbers are short-lived coordination
  identifiers, not long-lived external keys, so unbounded (if slow) growth is not a correctness
  or resource concern at pre-1.0 scale. **If revisited:** track the lowest free slot (e.g. a
  sorted set of released numbers consulted before incrementing the counter) rather than
  redesigning the allocation scheme — no code change now.

- **Unqualified `IMongoDatabase` singleton registration — resolved (T4.3, 2026-07-05: documented as a consumer constraint).**
  `UseMongoDbPersistence` registers a single unkeyed `IMongoDatabase` (`WolverineMongoDbExtensions.cs`).
  An app that also registers its own unkeyed `IMongoDatabase` collides with it (DI resolves the last
  registration for a single-service request). **Decision: document, do NOT switch to keyed/dedicated
  registration.** Every code-generated frame resolves the database by type — `TransactionalFrame`
  (which also builds `MongoDbUnitOfWork`), the saga frames, and the entity frames all use
  `chain.FindVariable(typeof(IMongoDatabase))` — so a keyed/dedicated registration would force a keyed
  lookup through every frame's variable resolution plus `MongoDbUnitOfWork`: a high-blast-radius codegen
  change for a rare conflict (validated against both saga AND entity codegen — the reason T4.3 depends on
  D6 + T1.1). The constraint and the app-level workarounds (reuse Wolverine's handle; resolve a different
  database via `IMongoClient.GetDatabase(...)`; register the app's own under a keyed service / wrapper type)
  are documented in `README.md` ("The registered `IMongoDatabase`") and `CLAUDE.md` (Key Design Decisions).
  Revisit only if a real consumer needs a second unkeyed `IMongoDatabase` and a thin `WolverineMongoDatabase`
  wrapper the frames resolve proves contained.

- **`HasLeadershipLock` external-delete edge (residual, low priority).** The 75%
  lease margin means a node stops reporting leadership well before the lease
  expires, so a competing node can take over safely. The remaining residual: if
  the lock document is deleted externally (e.g. manual MongoDB intervention) while
  a node is inside the 75% window, that node still believes it holds leadership
  until its cached `ExpiresAt` crosses the margin. Self-corrects within one lease
  duration; acceptable for the current model.

- **Multinode leadership compliance — UN-GATED (2026-07-05, T4.5).** The upstream
  `leadership_election_compliance` facts were historically compile-gated behind `#if RUN_MULTINODE`:
  against WolverineFx 6.2.2, `leader_switchover_between_nodes` and the dependent
  `singular_agent_is_only_running_on_one` required the lowest-numbered surviving node to win a
  leadership-claim race that core decided by lock-arrival order, which our `w:majority+j:true` lock
  lost ~half the time; no `configureNode` knob fixed it (decision 2026-06-16: **declined** the
  "lowest live node wins" change — a test tie-breaker, not a production requirement, and it would
  degrade real failover). Full analysis + the declined code:
  `docs/superpowers/plans/2026-06-16-task6-multinode-compliance-findings.md`.

  - **Resolution (WolverineFx 6.9.0).** V6.9.0 reworked these facts — `leader_switchover_between_nodes`
    now uses a slow heartbeat plus an explicit `CheckAgentHealth` trigger (removing the
    lock-arrival-order race), and the new `take_over_leader_ship_if_leader_becomes_stale_with_racing_nodes`
    fact is built around the "any healthy node leads" model this provider already implements — so
    un-gating did **not** require the declined lowest-node election. Verified **5× consecutive green
    on BOTH net9.0 and net10.0** (10/10 runs of the full `Category=multinode` suite, 17/17 each
    including all 13 leadership facts) on 2026-07-05. The `#if RUN_MULTINODE` guard was removed; the
    suite's `[Trait("Category","multinode")]` routes it into CI's existing multinode step (no `ci.yml`
    change — that step already runs `dotnet test --filter "Category=multinode"`). Production confidence
    also continues to come from `multinode_end_to_end.cs` (exactly-once scheduling + dead-node rescue).
    One net9.0 run showed a single `fan_out_message_to_all_nodes` duration outlier (~16 min vs ~10 s,
    still green, error-free log) attributed to a local Docker/host scheduling stall — net10.0 ran the
    identical suite 5× at max 8 s/test, corroborating an environment transient, not a coordination defect.

- **Lease fencing token (epoch) — decision (T4.6, 2026-07-05: document/defer).** The leader lock
  document (`MongoDbMessageStore.Locking.cs`: `Id`, `NodeId`, `ExpiresAt`) has no fencing token
  (monotonically increasing epoch). A fencing token would let store writes carry the epoch and
  reject writes from a node holding a stale epoch, closing the residual where a paused node still
  believes it holds leadership for a brief window (see the `HasLeadershipLock` external-delete
  edge above). **Decision: not needed for store-only leader work; deferred as a future hardening
  option.** The 75%-lease margin already mitigates the stale-leadership window for internal
  coordination (the leader stops acting before a competitor can legitimately take over); a fencing
  token only earns its complexity once leader-scoped **external** side effects (writes to a
  system outside this store that must reject stale-epoch callers) become common. No code change.
  **Second motivation recorded (F11, 2026-07-26).** The two-tick dead-node ownership release
  (`MongoDbMessageStore.Durability.cs`, `ReleaseDeadNodeOwnershipAsync`) has one residual it
  deliberately does not close: if a **live** node's `wolverine_nodes` document is deleted while the
  node is still claiming — a reaper removing a partitioned or GC-paused node rather than a dead one —
  its in-flight envelopes are released after two ticks and can be processed twice. This is the same
  semantic the RDBMS single-statement release has (it releases the moment the node row is gone), so
  it is not a regression and was explicitly out of F11's scope. Closing it needs an **ownership**
  fencing token (the epoch stamped on `ownerId` claims, checked on the claim write), which is the
  same machinery as above applied one layer down. Still deferred.

- **`IListenerStore` still `NullListenerStore` — non-goal for now, cheap optional follow-up shape recorded.**
  `MongoDbMessageStore.Listeners` returns `NullListenerStore.Instance`, matching Cosmos/RavenDb's
  own "follow-up" state (T3.1, `docs/superpowers/plans/2026-06-21-parity-non-goals.md`). No
  consumer has asked for durable listener persistence. **If demand appears:** a `wolverine_listeners`
  collection with `{ uri: string }` documents, a unique index on `uri`, idempotent registration via
  `ReplaceOneAsync(IsUpsert=true)`, gated on `EnableDynamicListeners && Role==Main` (mirroring
  `RdbmsListenerStore`) — otherwise keep `NullListenerStore.Instance`.

- **Multi-tenancy — non-goal (documented).** `TenantIds` stays empty and `ITenantedMessageSource`
  is not implemented, matching Cosmos/RavenDb. See
  `docs/superpowers/plans/2026-06-21-parity-non-goals.md` for the rationale and the app-level
  tenant-field-routing workaround.

- **Query-spec frames (`TryBuildFetchSpecificationFrame`) — non-goal (documented).** Left at the
  `IPersistenceFrameProvider` default (`false`); Marten/EF Core-only concept with no MongoDB
  analogue. See `docs/superpowers/plans/2026-06-21-parity-non-goals.md`.

- **Soft-delete (`DetermineFrameToNullOutMaybeSoftDeleted`) — non-goal (documented).** Returns `[]`,
  matching every provider except Marten. See `docs/superpowers/plans/2026-06-21-parity-non-goals.md`
  for the app-level `is_deleted` workaround.

- **Demo app has no `MongoDbUnitOfWork` example — resolved (T4.1).** `RecordOrderAuditHandler`
  (`demo/src/OrderDemo.Application/Audit/RecordOrderAuditHandler.cs`) accepts `MongoDbUnitOfWork`
  directly and writes an `OrderAuditEntry` through `Collection<T>("order_audit_entries")` —
  no repository layer — wired to `POST /orders/{id}/audit`. `OrderAuditTests` proves the write
  rolls back with the surrounding transaction (`cmd.ForceFailure` hook, mirroring
  `saga_atomicity.cs`'s pattern). Sits alongside the existing repository +
  `IClientSessionHandle` example so consumers can compare both patterns side by side.

- **Demo saga cascade events have no consumer — resolved (T4.2).** `OrderFulfillmentSaga` returns
  `FulfillmentShippedEvent` / `FulfillmentCompletedEvent`; `FulfillmentStatusProjector`
  (`demo/src/OrderDemo.Infrastructure/Projectors/FulfillmentStatusProjector.cs`) now consumes both
  via a local durable queue (`Program.cs` + `OrdersFixture`) and maintains the
  `fulfillment_delivery_statuses` read model — delivery status/timestamps `OrderSummary` does not
  track. `SagaFlowTests.ShipAndConfirmOrder_ProjectsFulfillmentDeliveryStatus` exercises the full
  saga → outbox → consumer path end to end.

- **Index migration — decision (T4.6, 2026-07-05; re-affirmed post-1.0 2026-07-10: document/defer).**
  The hardening pass replaced single-field `executionTime` and outgoing `ownerId` indexes with
  compound alternatives (`ensureIndexesAsync` in `MongoDbMessageStore.Admin.cs`), and the outgoing `destination` and
  `deliverBy` single-field indexes are no longer created, because no query uses them (#330).
  Deployments created earlier keep these indexes in place — MongoDB does not drop superseded indexes
  automatically, and `ensureIndexesAsync` only creates, never drops. **Decision: harmless,
  deferred.** The old indexes remain valid and impose no correctness issue; the unused outgoing ones
  only add a write to every outbox insert and delete. The remedy is a manual drop, for example
  `db.wolverine_outgoing_envelopes.dropIndex("destination_1")` and `dropIndex("deliverBy_1")`.
  `RebuildAsync` is not a remedy: `ClearAllAsync` empties the system collections with `DeleteMany`,
  which keeps their indexes, and it deletes every inbox, outbox, dead-letter and node document.
  This was originally framed as a "before 1.0" checkpoint —
  the package shipped [1.0.0] on 2026-07-06 with no migration step added, so this is now a
  standing post-1.0 decision, not a lapsed pre-1.0 TODO. **If revisited:** add an explicit
  `Admin.MigrateAsync()` step that drops the specific superseded index names before
  `ensureIndexesAsync` runs — no migration step exists today.

- **Bounded NuGet dependency ranges — reversed by review decision (2026-07-26).** The post-1.0.0
  hardening pass (F14) had changed `Directory.Packages.props` to bracketed major-version ranges
  (`WolverineFx [6.x,7.0.0)`, `MongoDB.Driver [3.x,4.0.0)`) so the packed nuspec would refuse an
  incompatible restore instead of failing at runtime — the argument being that
  `MongoDbSagaStoreDiagnostics`'s reflection bridges into Wolverine internals are non-throwing by
  design and would degrade *silently* against an unexpected major. **Decision on PR #177: drop the
  bounds; plain single versions in both `Directory.Packages.props` files.** The bracketed form never
  shipped (it sat unreleased after [1.0.0]), and Wolverine's own repo pins its store drivers the
  same plain way (`Marten`, `Microsoft.Azure.Cosmos`, `RavenDB.Client`). **Do not re-add the
  brackets as a "fix"** — the open-ended `>= x.y.z` in the nuspec is the intended state. **If
  revisited:** the range belongs on the two `PackageReference`s in
  `src/Wolverine.MongoDB/Wolverine.MongoDB.csproj` via `VersionOverride` (verified to produce a
  bounded nuspec while leaving the version file on single plain versions), not in the shared
  `Directory.Packages.props`.

- **Legacy dead-letter compatibility branch — remove in a future major (2026-09-08).**
  `forEnvelopeIds` (`MongoDbMessageStore.DeadLetters.cs`) carries an `$or` branch matching
  documents written before the dead-letter identity split: `_id` in the requested ids **and**
  `envelopeId` missing or `Guid.Empty`. `DeadLetterMessage.ResolvedEnvelopeId` has the matching
  fallback. `ensureIndexesAsync`'s backfill drains the legacy shape, but it only runs from
  `MigrateAsync` (`RebuildAsync` also reaches `ensureIndexesAsync`, but only after `ClearAllAsync`
  has deleted every dead letter, so it migrates nothing), and the branch must stay while
  `AutoCreate.None` deployments can still hold un-migrated documents. **If revisited:** drop the
  branch, the `ResolvedEnvelopeId` fallback and the backfill together at the next major, along with
  the regression test
  `legacy_document_without_envelope_id_stays_addressable_by_guid`
  (`src/Wolverine.MongoDB.Tests/dead_letter_identity.cs`), which is the fact that goes red if the
  branch is removed early.
- **Set-based scheduled claim — efficiency, deferred.** `PublishDueScheduledMessagesAsync`
  (`MongoDbMessageStore.Durability.cs`) claims one document per `FindOneAndUpdate` inside a
  `foreach`, so a full batch costs `RecoveryBatchSize` sequential round trips while the
  scheduled-job lock is held; SQL Server and Postgres each do a single set-based reassign. The
  idiom already exists in the same file — `RecoverOrphanedOutgoingAsync` does an `UpdateMany` with
  a CAS guard and then re-reads which ids it actually won. **Deferred** because the per-document
  form is what yields the `ReturnDocument.After` document the enqueue path consumes; a batched form
  would need an extra re-read round trip to recover it. ⚠️ **If taken, the `ExecutionTime <= now`
  conjunct MUST be carried into the batch filter**, or the mid-poll reschedule fix is silently
  undone.

- **Post-claim due-time re-check — defence in depth, deferred.** The execution-time conjunct on the
  claim closes the select→claim window, but a reschedule landing *after* a document is claimed is
  still lost: the document is already `Incoming`, so `RescheduleAsync`'s own `Status == Scheduled`
  guard makes it a no-op, the envelope is already in the in-memory local queue, and the upstream
  `Task`-returning signature surfaces no matched count. The claimed document already carries what
  is needed to detect this — `IncomingMessage.Read()` copies the (possibly rescheduled)
  `ExecutionTime` into `envelope.ScheduledTime` — so an `IsScheduledForLater(now)` check before
  `EnqueueAsync` could catch it. **Deferred:** it must hand the document back
  (`Status = Scheduled`, `OwnerId = AnyNode`) rather than drop it, which is a second write path
  with its own failure modes and tests. The residual is shared by every sibling provider.

## Deferred from the WolverineFx 6.65 upgrade

Each entry is a WolverineFx 6.65 capability this provider does not implement, with the reason and the place to start.

- **`TryBuildTransactionalDeduplication` (GH-4505): the claim is not inside the MongoDB transaction.** The claim is a
  sessionless insert, and core releases it once after a rollback, so nothing is lost or stranded. Claiming on the handler session
  would make the claim and the handler commit together. **Extension point:** implement the hook in
  `MongoDbPersistenceFrameProvider` and emit the claim on the open session. A duplicate-key error inside a MongoDB
  transaction aborts the whole transaction, so the claim must be a conditional write that reports a duplicate without throwing.
- **`IReplayableDeduplicationStore` is not implemented (GH-4742).** It backs `[DeduplicatedWithResponse]` HTTP endpoints, which
  `EnableDeduplicatedResponses` turns on. The store claims an id with a request fingerprint and a claim token, records the
  response, and replays it to a repeat. It needs its own collection and an `Enabled` flag, apart from `wolverine_deduplication`.
  **Extension point:** a second store class with its own collection, registered next to the message store.
- **`IDeadLetters.Capabilities` is `DeadLetterCapabilities.None`.** Core defines `FailureGroups`, `OperationCounts`,
  `ArchiveAndRestore`, `ReplayHistory` and `ExceptionMessageMatching`, and offers each feature only when the store advertises it.
  **Extension point:** `MongoDbMessageStore.DeadLetters.cs`. Each flag needs its own document fields and operations, for
  example a state element on `DeadLetterMessage` for archive and restore.
- **`ISagaStoreDiagnostics` query and completion are not implemented** (`SagaTerminationCompliance` is not adopted). The read
  surface lists and reads sagas only. **Extension point:** `MongoDbSagaStoreDiagnostics`, which already reads the
  `wolverine_saga_*` collections.
- **`INodeAgentPersistence.AdvertisesNodeLoad` is false (GH-4593).** The contract is that the store persists and reads back
  `WolverineNode.LoadFactor`. Core does not refuse `CapacityAwareAssignment` on a store that answers false. It logs a warning
  at start, and agent placement ignores capacity. **Extension point:** a load element on the `wolverine_nodes` document,
  written by the heartbeat in `MongoDbMessageStore.NodeAgents.cs`.
- **`InboxStaleTime` is not honoured.** Core measures the age from the last claim of the row (receipt, recovery, or a scheduled
  retry coming due), not from `receivedAt`. A node that holds a row restarts that clock through `IMessageInboxHeartbeat`, and
  recovery reads stale rows through `IDurabilityPassInboxSource.LoadRecoverableIncomingAsync(staleBefore, ...)`. The RDBMS
  stores keep the clock in an extra inbox column. This store implements neither interface, so recovery takes only rows owned by
  any node. **Extension point:** a claim-time element on `IncomingMessage` that every claim sets,
  `IMessageInboxHeartbeat.RestartStaleClockAsync` on the inbox, and the pass source in `MongoDbMessageStore.Durability.cs`.
- **A failed incoming claim page can leave claimed rows owned until the next release.** `RecoverOrphanedIncomingAsync` claims
  a page with `TryClaimIncomingAsync`, one update per row. If a claim fails part way through the page with a non-retryable error,
  the rows already claimed on that page stay owned by the live node. Shutdown, Solo startup or the Balanced dead-node sweep
  releases them. **Extension point:** a catch block around the claim loop. It must release only the confirmed winners, never the
  envelope that was in flight, because a release by id could clear a claim that another node made.
- **`PreferredEnvelopeIdGeneration` reports no preference.** `IMessageStore.PreferredEnvelopeIdGeneration` (GH-4902) is a hint
  that is null by default. Wolverine adopts it only when every store agrees and the application did not set
  `EnvelopeIdGeneration`. Null is a valid answer. **Extension point:** override the property on `MongoDbMessageStore`.

## Deferred from the WolverineFx 6.38 upgrade (2026-09-15)

- **`RecurringMessageCompliance.the_opt_in_is_schema_neutral_for_hosts_without_schedules` cannot
  pass for a non-Weasel store** (casts to `Weasel.Core.Migrations.IDatabase`,
  `RecurringMessageCompliance.cs:531`; upstream only the four RDBMS providers inherit the suite).
  `recurring_message_compliance` hosts the suite by composition — a private `Bridge` subclass and
  one owned forwarding fact per upstream fact, the pattern `RavenDbFaultPublishingTests` uses for
  `DurableFaultPublishingCompliance` — and owns a same-named MongoDB-native fact asserting the same
  contract against collections; `every_upstream_fact_is_owned_here` fails if upstream adds a fact
  that is not forwarded. **Upstream ask:** make the schema-object enumeration a `protected virtual`
  hook; then inherit the suite directly again and delete the bridge. Store-level counterpart:
  `recurring_messages.the_opt_in_is_schema_neutral`.
- **A value returned from an `AfterCommit` method is not a cascading message** (post-commit frames
  are plain `MethodCall`s; `HandlerChain` cascades only handler return values) although
  `WolverineAfterCommitAttribute`'s doc comment implies otherwise. Documented in README; worth an
  upstream doc fix or feature.
- **`ClearAllWolverineStorageCompliance` is not adopted:** it requires a database-backed queue
  transport, which MongoDB does not have.
- **Node-record TTL index is fixed at 14 days** while the agent now prunes on
  `NodeEventRecordExpirationTime` (default 5 days). Aligning the index would need a `collMod`
  migration on existing deployments; the TTL is a backstop only, so it was left alone.
- **`WolverineFx.ComplianceTests` is on NuGet (6.65.1):** the submodule could be retired in favour
  of the package reference (`UseWolverineSource=false` path already works). Kept for now because
  the project-reference build is what CI runs and gives one consistent `Wolverine.dll`.
- **Upstream inconsistency observed:** the RDBMS dead-letter admin ANDs `MessageIds` with the other
  filters, RavenDb/Cosmos (and this provider) give `MessageIds` precedence as the query's doc comment
  says. Not changed here.

## Deferred from saga persistence (S6–S14)

- **`ISagaStoreDiagnostics` — implemented (T2.1, PR #131), with an upstream-contribution caveat.**
  MongoDB now implements this saga-explorer interface (RavenDb does; Cosmos does not) in
  `Internals/MongoDbSagaStoreDiagnostics.cs`, registered by `UseMongoDbPersistence`. Functional
  test coverage lands in T2.2 (`test/saga-store-diagnostics`).
  - **⚠️ Address when contributing this provider upstream to Wolverine.** The implementation reaches
    three Wolverine core members that are `internal` and therefore inaccessible from this **external**
    package — it is not on Wolverine's `[assembly: InternalsVisibleTo]` list, unlike the in-repo
    RavenDb/Marten/EF Core/RDBMS providers, which call them directly: `SagaDescriptorBuilder.Build`,
    `WolverineOptions.HandlerGraph`, and `HandlerGraph.Container`. They are bridged via isolated,
    cached, non-throwing reflection in the three `Resolve*` methods of `MongoDbSagaStoreDiagnostics`,
    with one `TODO(upstream)` marker in the class remarks that covers all three. When this provider is moved into the Wolverine repo,
    add `Wolverine.MongoDB` to Wolverine's `[InternalsVisibleTo]` (alongside `Wolverine.RavenDb`) and
    collapse each reflective bridge to the direct member access every sibling provider uses — e.g.
    `buildDescriptor` becomes the one-liner
    `SagaDescriptorBuilder.Build(_runtime.Options.HandlerGraph, sagaType, "MongoDb")`. Until then, the
    reflection is pinned to and validated against the `external/wolverine` submodule (WolverineFx 6.x).

- **Saga-specific indexes — decision (T4.6, 2026-07-05: document/defer).** `ensureIndexesAsync`
  (`MongoDbMessageStore.Admin.cs`) creates indexes on the system collections only (incoming,
  outgoing, dead-letter, node-records); saga collections (`wolverine_saga_*`) get only the
  implicit MongoDB `_id` unique index from the driver. **Decision: sufficient today, deferred.**
  The current saga access pattern is exclusively load/insert/update/delete by `_id` (via
  `MongoSagaOperations` in `SagaFrames.cs`), which the implicit index already serves. Secondary
  indexes (filtering sagas by status fields, range scans) are only worth the write-amplification
  cost once a concrete query pattern demands one. **Extension point:** `ensureIndexesAsync` /
  `RebuildAsync` (`MongoDbMessageStore.Admin.cs`) is where per-collection saga indexes belong when
  that need arises — no code change now.

- **Contribute the non-`Id` saga identity-convention matrix upstream — deferred (F6, 2026-07-26).**
  `Wolverine.ComplianceTests` covers only `Id`-membered sagas: `String`/`Guid`/`Int`/`Long`
  `IdentifiedSagaComplianceSpecs` all run on `BasicWorkflow<TStart,TCompleteThree,TId>`, whose identity
  member is `Id`. **No upstream spec exercises any of the other four identity conventions Wolverine
  itself resolves** (`[SagaIdentity]`, `{TypeName}Id`, `{Name-minus-Saga}Id`, `SagaId`) — which is why
  this provider shipped 1.0.0 unable to persist any of them, with a fully green suite. The coverage now
  lives in `src/Wolverine.MongoDB.Tests/saga_identity_conventions.cs`, written in compliance style (one
  POCO per convention, lifecycle-driven start→update→complete, no Mongo-specific assertions in the
  *arrange* half) precisely so it can be lifted into `Wolverine.ComplianceTests` later. **Deferred, not
  abandoned:** every saga provider is equally exposed to this gap, so the natural home is upstream, and
  the natural moment is when this provider is contributed (see the `ISagaStoreDiagnostics` entry above,
  which is gated on the same event). The Mongo-specific assertions to drop when lifting are the direct
  `_id` BSON-type reads; the lifecycle assertions transfer as-is.

- **`AgentAssignmentDocument.Id`/`AgentUri` duplication — decision (F16, 2026-07-27: document/defer).**
  `AgentAssignmentDocument` (`Internals/AgentAssignmentDocument.cs`) stores the agent URI twice:
  once as the BSON `_id` (`Id`, the natural key every write already keys on) and again verbatim in
  the `agentUri` element (`AgentUri`), which every read (`AssignAgentsAsync`/`GetAgentsAsync`/
  `AllAgentsAsync` in `MongoDbMessageStore.NodeAgents.cs`) re-parses back into a `Uri`. F16 was
  scoped to behavior-preserving code refactors only (no document-schema changes), so this is
  deliberately left as-is rather than folded into that PR. **Decision: harmless, deferred** — the
  duplication costs one redundant string per document, not a correctness issue, and dropping
  `AgentUri` in favor of re-deriving it from `Id` (`new Uri(doc.Id)`) is a document-shape change
  that needs its own red-first test pass, not a drive-by. **If revisited:** replace `AgentUri`
  reads with `new Uri(x.Id)` and remove the `agentUri` element/property, verifying no consumer
  (test or app) reads the `agentUri` field directly first.

- **Upstream: RavenDb and Cosmos scope `RemoveAssignmentAsync` as of V6.65.1. Closed, nothing to
  raise.** Both now refuse to delete a row another node owns, citing GH-4407:
  `RavenDbMessageStore.NodeAgents.cs:233-256` loads the document under optimistic concurrency and
  returns early when `NodeId` is not this node's, and
  `CosmosDbMessageStore.NodeAgents.cs:266-290` reads the item, returns early on the same comparison, and
  conditions the delete on the ETag of that read. So all five RDBMS providers, both document stores and
  this provider agree on the predicate. An earlier note here said both document stores ignored `nodeId`
  and wanted a one-line PR against each. That was true of an older Wolverine, not of the pinned
  submodule.

## Untested-but-inspected paths (add deterministic coverage later)

- Bulk `StoreIncomingAsync` non-duplicate-error rethrow branch (no clean way to
  force a non-duplicate bulk write error against a real Mongo).
- `MoveToDeadLetterStorageAsync` poison-message serialization-failure path (hard
  to force a serialization failure on a real envelope).
- The reschedule-after-claim residual (see "Post-claim due-time re-check" above) has
  no test, because it is not fixed. `scheduled_claim_recheck.cs` covers only the
  select→claim window that the `ExecutionTime <= now` conjunct closes.

## Control transport

- **Change-stream listener, deferred.** The `mongocontrol` listener polls `wolverine_control_messages`
  once a second, like every sibling provider. A change stream on the collection would push control
  messages with sub-second latency and the library already requires a replica set, but it adds a
  long-lived cursor per node and resume-token handling. Revisit if a consumer needs faster agent
  handoff than one second; the durability timers it coordinates run at seconds to minutes today.

- **`singular_agent_is_only_running_on_one` runs on a TCP control endpoint, deliberately.** The
  upstream fact asserts exclusivity the instant any host reports the `simple://` agent, with no
  settling time. Agent handoff over a polled control
  transport costs up to a poll interval, which widens the window where a new leader re-drives a
  start the previous leader already dispatched (`NodeAgentController.StartAgentAsync` writes the assignment
  row only after the destination starts, and the next leader does not inherit the previous leader's in-memory
  record of dispatched starts), so the assertion samples inside it. A newly elected leader holds back
  such bare first-time placements for `Durability.LeaderTakeoverHoldEvaluations` evaluations (default 1)
  while another node runs agents (GH-4897, `holdUnplacedAgentsAfterTakeover`). That narrows the window
  but does not close it: a start that takes longer than the hold to surface as an assignment row is
  placed again, and the orphans of a stale node are never held. That fact is the only
  coverage anywhere of a `SingularAgent` running on at most one node: `simple://` appears in no other
  fact, the `expectExactlyOneCopyOfEachAsync` and `expectOneCopyWithARowNamingItsNodeAsync` helpers
  are only ever pointed at the twelve `fake://` agents, and `AssignmentWaiter.HasReached`
  (`Wolverine/TestingExtensions.cs:345-347`) filters the `simple` scheme out. So excluding or
  skipping it would leave that property untested rather than covered elsewhere, and
  `leadership_election_compliance.cs` keeps `UseTcpForControlEndpoint()` instead. Upstream splits the
  same way: `RavenDbTests.LeaderElection/leadership_election_compliance.cs:44` configures TCP and a
  separate `control_queue_leadership_election_compliance.cs` runs the battery over the native queue.
  Nothing to fix in the transport, and the transport's own contract stays covered by
  `control_transport_compliance` and `control_queue_tests`.
  Two measurements from settling this, so nobody repeats them. The failure is
  environment-sensitive rather than deterministic: on one workstation the fact passed 25 of 25 runs
  over `mongocontrol`, including 6 pinned to two logical CPUs to widen the race, and the full
  category passed 48 of 48 four times, while the same code failed on both frameworks on a CI runner.
  And the earlier claim here that a lagging stop causes the duplicate is wrong: the failing CI log
  contains no "Successfully stopped agent" line at all (`NodeAgentController.cs:597`), so no stop was
  in flight. The duplicate is an unretracted start, not a late stop.
  This repository splits the same way. `control_queue_leadership_election_compliance.cs` runs the
  battery over `mongocontrol`, and `.github/workflows/ci.yml` excludes only
  `singular_agent_is_only_running_on_one` from that copy, by name. So 22 of the suite's 23 specs are
  gated on the native transport, among them
  `every_agent_runs_exactly_once_after_the_leader_dies_with_its_starts_in_flight`,
  which drives the same scenario the excluded fact does, a
  leader dying with its starts in flight, but waits up to 60 seconds for convergence instead of sampling
  an instant. Convergence is therefore gated on `mongocontrol`, and the only fact not gated there is the
  instantaneous exclusivity assertion, which the TCP class still gates.
  Running that one on `mongocontrol` too needs per-test retry. This test project runs on Microsoft.Testing.Platform, and CI
  configures no retry. Upstream's harness retries and reports a pass-on-retry as green (`build/SupervisedTests.cs:188-190`).

- **Upstream: let the durable assignment row decide exclusivity.** The fix for the fact
  above belongs in core, not here. `NodeAgentController.StartAgentAsync`
  (in `external/wolverine/src/Wolverine/Runtime/Agents/NodeAgentController.cs`) starts the agent first
  and writes the assignment row afterwards, through `upsertAssignmentAsync`, so while a start is in
  flight nothing durable says the agent is taken. The only record of it is the dispatching leader's
  in-memory ledger, which the next leader does not inherit (the ledger is leader-only and in memory, in
  `NodeAgentController.EvaluateAssignments.cs`). Calling `TryClaimAssignmentAsync` at the top of `StartAgentAsync` and returning on
  `false` would put the arbitration on a single atomic write, so a re-driven start loses the claim and
  never runs. Every provider already implements that method, this one,
  `TryClaimAssignmentAsync` in `MongoDbMessageStore.NodeAgents.cs` (an `_id`-unique insert whose duplicate-key branch reports
  whether the surviving row already names this node), and core calls it from a single site today, the
  reconciliation sweep's "no durable row anywhere" branch (`NodeAgentController.Reconcile.cs:186`).
  Three things a patch would have to settle. `LeaderUri` is excluded from the sweep
  (`NodeAgentController.Reconcile.cs:58-59`) and needs excluding from the claim too, because the election
  places the leader agent rather than the assignment grid. The idempotent-restart path
  (`NodeAgentController.cs:363-373`) depends on "already mine returns `true`", which
  `NodePersistenceCompliance.cs:293` pins for every provider. And a claim that lands before a start that
  then throws leaves a claimed-but-not-running row, which is the sweep's other mismatch direction and
  already heals itself (`NodeAgentController.Reconcile.cs:151-159` restarts it).
  This is work for an upstream PR, not for this repository. Raise it with the `ISagaStoreDiagnostics`
  internals note above when the provider goes upstream.

- **`Xunit.Sdk.TestPipelineException` with two facts never run, pre-existing.** A repeated full
  `Category=multinode` run sometimes aborts the whole test host partway through, and the summary line
  still reports no failures, so only the exit code gives it away. Reproduced at commit `8e82c99`,
  where the two-host suites still called `UseTcpForControlEndpoint()`, so switching them off TCP is
  ruled out as the cause. Seen again while verifying the native leadership class: two consecutive
  net10.0 aborts at 18 of 66 facts, exit code `-1073740940` (`0xC0000374`, `STATUS_HEAP_CORRUPTION`),
  landing between test classes rather than inside a fact, with all 18 executed facts passing. The
  same command then returned 66/66 twice, and net9.0 returned 66/66 throughout, so it is not a
  cumulative-load threshold: runs completing 37 and 48 facts passed while the aborting run died at
  18. Both aborts fell in a window before the machine suspended, which is the leading explanation.
  What this change does alter is the blast radius. The category is now 66 facts in one process, and
  this repository runs one plain `dotnet test` per step with no retry, so a single host crash costs
  the entire step where upstream's harness would retry in a fresh process and report green
  (`build/SupervisedTests.cs:188-190`). Watch for it on CI runners; if it recurs there, per-test retry
  stops being a nicety.
