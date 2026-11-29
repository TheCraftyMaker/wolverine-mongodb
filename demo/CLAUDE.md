# OrderDemo

## Overview

CQRS order-management API demonstrating `Wolverine.MongoDB` with RabbitMQ. Write side persists orders to MongoDB; application events flow through the transactional outbox to RabbitMQ; read side projects order summaries via a durable inbox consumer.

**Framework:** ASP.NET Core (.NET 9)  
**Message bus:** Wolverine 6.x  
**Persistence:** MongoDB (replica set required)  
**Transport:** RabbitMQ  
**Outbox:** `Wolverine.MongoDB` (consumed from the CI-packed nupkg in CI; from nuget.org for local dev)

---

## Project Layout

```
demo/
  src/
    OrderDemo.Api/              ← Entry point: Wolverine + Mongo + Rabbit wiring, endpoints
    OrderDemo.Application/      ← Command handlers (PlaceOrder, ShipOrder, CancelOrder, ApplyDiscount)
                                   Sagas/OrderFulfillmentSaga.cs ← saga: Guid id, start/continue/complete
                                   Notes/OrderNoteHandler.cs ← [Entity]/Insert|Update|Delete<OrderNote>
                                   Feedback/CustomerFeedbackHandler.cs ← [Entity]/Insert<CustomerFeedback>, {TypeName}Id convention
                                   Audit/RecordOrderAuditHandler.cs ← MongoDbUnitOfWork example (no repository)
    OrderDemo.Contracts/        ← Commands + application events + saga trigger/continue/complete messages
    OrderDemo.Domain/           ← Aggregate root (Order), domain events, value objects
    OrderDemo.Infrastructure/   ← Repositories, read-model projector, DI bootstrap
                                   Projectors/FulfillmentStatusProjector.cs ← saga-cascade-event consumer
  tests/
    OrderDemo.IntegrationTests/ ← Testcontainers-based end-to-end tests
                                   SagaFlowTests.cs ← 8 saga integration flows (incl. cascade projection)
                                   OrderNoteFlowTests.cs ← entity persistence flow tests
                                   CustomerFeedbackFlowTests.cs ← {TypeName}Id-convention identity round-trip (F6/F7)
                                   OrderAuditTests.cs ← MongoDbUnitOfWork atomicity tests
  docker-compose.yml            ← MongoDB replica set + RabbitMQ
  Directory.Packages.props      ← Central package versions (independent from root)
  nuget.config                  ← Points to nuget.org (local-ci source added by CI)
```

---

## Message Flow

```
HTTP POST /orders
  → PlaceOrderHandler
      │ (MongoDB transaction auto-applied by Wolverine)
      ├─ Persist Order aggregate (via IClientSessionHandle)
      ├─ Reserve inventory (same transaction)
      └─ Return OrderPlacedApplicationEvent
           └─ Written to wolverine_outgoing_envelopes (same transaction)
           └─ Outbox relay → RabbitMQ exchange "order-app-events"
                                 → Queue "order-projections"
                                      → OrderSummaryProjector (durable inbox)
                                           → Upsert OrderSummary read model

OrderFulfillmentSaga (Handle(OrderShippedApplicationEvent) / Handle(ConfirmDeliveryCommand))
  → cascades FulfillmentShippedEvent / FulfillmentCompletedEvent
       └─ Written to wolverine_outgoing_envelopes (same transaction as the saga write)
       └─ Local durable queue → FulfillmentStatusProjector
                                      → Upsert FulfillmentDeliveryStatus read model
```

---

## Key Wolverine Configuration (Program.cs)

- `opts.UseMongoDbPersistence(databaseName)` — registers MongoDB outbox/inbox
- Durability mode is config-driven (`Wolverine:DurabilityMode`, default `Solo`); `Balanced` enables multi-instance coordination over Wolverine.MongoDB's native `mongocontrol` transport, provisioned automatically
- `opts.Policies.AutoApplyTransactions()` — auto-wraps handlers using `IMongoDatabase` in a transaction
- `.UseDurableInbox()` on the projection queue — inbox persistence for at-least-once delivery
- `opts.PublishMessage<T>().ToRabbitExchange(...)` — outbox-backed publish routing
- `opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated` — **required** once the
  `OrderFulfillmentSaga` shares `OrderPlacedApplicationEvent`/`OrderShippedApplicationEvent` with the
  `OrderSummaryProjector`. Wolverine builds one chain per message type and a saga chain clears
  co-registered non-saga handlers, so without `Separated` mode the saga would silently drop the
  projector and the read model would stop updating. Separated mode runs each handler independently.

## Transaction Atomicity Pattern

The demo uses the **repository pattern** with explicit `IClientSessionHandle` threading.
Handlers accept `IClientSessionHandle` (injected by Wolverine's generated frame) and pass it
to repository methods so all MongoDB writes are scoped to the same transaction:

```csharp
public static async Task<AppEvent> Handle(Command cmd, IClientSessionHandle session, IOrderRepository repo, ...)
{
    // session-bound write → atomic with outbox
    await repo.AddAsync(order, session, ct);
    return new AppEvent(...); // cascaded to outbox on same transaction
}
```

Repositories accept `IClientSessionHandle` on all mutating methods, and on any read whose result the same
transaction then writes back (`IInventoryRepository.FindByIdAsync`): a read off the session misses the
transaction's own earlier writes, so a second order line for the same product would overwrite the first
reservation. Reads that only feed a response don't need it.

**Alternative — `MongoDbUnitOfWork`:** for handlers that write directly to collections without
a repository layer, `RecordOrderAuditHandler.cs` accepts `MongoDbUnitOfWork` as a handler
parameter, which threads the session automatically so it cannot be forgotten:

```csharp
public static async Task Handle(RecordOrderAuditCommand cmd, MongoDbUnitOfWork uow, CancellationToken ct)
{
    var entry = new OrderAuditEntry { Id = Guid.NewGuid(), OrderId = cmd.OrderId, Action = cmd.Action };
    await uow.Collection<OrderAuditEntry>("order_audit_entries").InsertOneAsync(entry, ct);
}
```

`cmd.ForceFailure` is a test-only hook (`OrderAuditTests`) proving the write above rolls back
with the surrounding transaction, mirroring `saga_atomicity.cs`'s `Boom` flag pattern. Full API
documented in the library [README](../README.md#domain-write-atomicity).

**Third option — no session parameter at all:** `OrderNoteHandler.cs` demonstrates generic
entity persistence (`[Entity]` load + `Insert`/`Update`/`Delete<T>` return values). Wolverine's
generated frame handles the session entirely — the handler never sees `IClientSessionHandle` or
`MongoDbUnitOfWork`. See the library [README](../README.md#entity-persistence). Entities have
no built-in optimistic concurrency (unlike sagas' `Version` guard); the repository pattern above
remains the path for app-controlled OCC.

`CustomerFeedbackHandler.cs` demonstrates the same surface against an entity with **no** member
named `Id` — `CustomerFeedback.CustomerFeedbackId` (the `{TypeName}Id` convention) — proving the
non-`Id` identity-convention fix end-to-end through the packaged library.

---

## Running

```bash
docker compose up -d                    # MongoDB rs0 + RabbitMQ
dotnet run --project src/OrderDemo.Api  # http://localhost:5000
```

API docs: `http://localhost:5000/scalar/v1`

## Testing

```bash
dotnet test  # Testcontainers auto-starts Mongo + Rabbit, no manual Docker needed
```

Test classes:
- `OrderCommandHandlerTests` — handler behavior
- `OrderBusinessRuleTests` — domain rules
- `OrderProjectorTests` — read-model projection
- `OutboxAtomicityTests` — proves transactional guarantee
- `SagaFlowTests` — 8 saga integration flows (start, continue, complete, missing-state,
  duplicate-message idempotency, across-restart state survival, saga/projector coexistence,
  saga-cascade-event projection via `FulfillmentStatusProjector`)
- `OrderNoteFlowTests` — entity persistence flows (`[Entity]`/`Insert`/`Update`/`Delete<OrderNote>`)
- `OrderAuditTests` — `MongoDbUnitOfWork` write + rollback atomicity (`RecordOrderAuditHandler`)

---

## Configuration (appsettings)

| Key | Value |
|-----|-------|
| `MongoDB:ConnectionString` | `mongodb://localhost:27017/?replicaSet=rs0&directConnection=true` |
| `MongoDB:DatabaseName` | `orderDemo` |
| `RabbitMQ:HostName` | `localhost` |
| `RabbitMQ:UserName` | `guest` |
| `RabbitMQ:Password` | `guest` |

---

## Dependencies

References `Wolverine.MongoDB` from nuget.org for local development (version pinned in
`Directory.Packages.props`). In CI, the `demo` job downloads the nupkg packed from the
same commit (`0.0.0-ci`) and adds it as a local NuGet source, so the integration tests
always exercise the freshly built library rather than a previously published version. This
is a separate solution from the library — no project reference to `src/Wolverine.MongoDB`.
