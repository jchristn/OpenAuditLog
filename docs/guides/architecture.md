# Architecture and delivery guarantees

OpenAuditLog separates **accepting** an event from **delivering** it. `AddEvent` writes the event to durable storage and returns; a background emitter then delivers it to each target, retrying until it succeeds or gives up.

```mermaid
flowchart LR
    P[Your code] -->|AddEvent| R{Redactor}
    R --> H[Integrity chain<br/>sequence + hash]
    H -->|one record per target,<br/>single transaction| S[(Store<br/>SQLite or custom)]
    S --> E[Emitter]
    E -->|in parallel| T1[Target A]
    E -->|in parallel| T2[Target B]
    T1 -->|success| HI[(History<br/>optional)]
    T1 -->|failure| B[Backoff and retry]
    B -->|attempts exhausted| DL[(Dead letters)]
```

## What happens on `AddEvent`

1. The entry gets a GUID if it has none, and its `MaxAttempts` is set from the argument or from `AuditLogOptions.MaxAttempts`.
2. If a `Redactor` is configured it runs first, so masked values never reach storage.
3. If integrity chaining is enabled, the event receives the next sequence number, the previous event's hash, and its own hash.
4. One record per destination target is inserted **in a single transaction**, together with the new chain head. The call returns only after the transaction commits (SQLite runs in WAL mode with `synchronous=FULL`).
5. The emitter is woken immediately, so delivery does not wait for `IntervalMs`.

`AddEvent` throws `InvalidOperationException` when no targets are registered and no `targetGuids` were given, because the event would otherwise be lost. Passing explicit `targetGuids` for targets that are not registered *yet* is allowed: those records stay pending until a target with that GUID is added, which is how events survive a restart before targets are re-registered.

## Delivery guarantees

| Guarantee | Detail |
|---|---|
| **Durable before acknowledged** | `AddEvent` returns after the store commits. Pending events survive process restarts. |
| **At-least-once** | A record is removed only after its target reports success. If the process stops between the target's success and the removal, the event is delivered again on restart. Make targets idempotent using `AuditLogEntry.GUID` (the Elasticsearch target does this automatically). |
| **Ordered per target** | With `PreserveOrder = true` (default) each target receives events in the order they were added. A failing event blocks later events for **that target only** until it succeeds or is evicted. Set `PreserveOrder = false` to let later events overtake a failing one. |
| **Targets are independent** | Each target is processed concurrently. A slow or failing target does not delay the others. |
| **Bounded retries** | Each failure (a `false` return, an exception, or a timeout) counts as an attempt. The next attempt waits for the `RetryPolicy` delay: exponential backoff with jitter. |
| **Nothing silently dropped** | After `MaxAttempts` failures the record moves to the dead-letter table (unless `EnableDeadLetter = false`), and `EntryEvicted` is raised. Dead letters can be inspected, requeued or purged. |

## The emitter loop

The emitter wakes every `IntervalMs`, or sooner when `AddEvent`, `AddTarget` or `RequeueDeadLetter` signals it. On each wake it starts a delivery worker for every target that is idle. A target that is still busy, for example waiting on a slow endpoint, is skipped, so one slow target never delays the others. When a target's batch was full, the emitter wakes again immediately, so a backlog drains at full speed.

Each worker processes one target:

1. Read up to `BatchSize` pending records for the target, oldest first.
2. Evict any record that has already used all its attempts.
3. Skip a record whose `NextAttemptUtc` is in the future. With `PreserveOrder` this ends the worker's run.
4. Deliver the record. On success, remove it (copying it to history if `RetainHistory` is on) and raise `EntryDelivered`. On failure, increment `Attempts`, record `LastError`, schedule `NextAttemptUtc`, save the record, then raise `EntrySendFailure`, or evict the record if its attempts are exhausted.

A target is never processed by two workers at once. `ProcessPendingAsync` runs one round for every target on demand, waiting for any target that is busy, and `FlushAsync` repeats rounds until one does no work. Set `StartEmitter = false` to drive delivery entirely yourself, for example in tests or batch jobs.

## Shutdown

`Dispose` / `DisposeAsync` cancels the emitter, waits up to `ShutdownTimeoutMs` in total for in-flight deliveries to finish, then closes the store. A delivery that does not succeed once shutdown has begun is **not** counted as an attempt, whether it threw, returned `false` or was cancelled. Pending records stay in the database and are delivered the next time it is opened. `Dispose` does not drain the queue; call `FlushAsync` first if you want that.

## Storage

The default store is `SqliteAuditLogStore`, with four tables:

| Table | Contents |
|---|---|
| `entries` | Pending records (one per event per target). The same table name and columns as v1.x, with columns added by migration. |
| `history` | Delivered records, when `RetainHistory` is enabled. |
| `deadletter` | Records that exhausted their attempts. |
| `chain` | The integrity chain head. |

Implement `IAuditLogStore` to use another database. `InMemoryAuditLogStore` is included for tests and non-durable use. Stores must be thread-safe and must make `Insert`, `CompleteDelivery`, `Evict` and `RequeueDeadLetters` atomic.
