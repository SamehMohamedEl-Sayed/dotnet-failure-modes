# Distributed failures in .NET

Each section describes the failure, the fix, and what the fix does *not* cover.
The code is in [`tests/FailureModes.Tests`](../tests/FailureModes.Tests).

## 1. Lost updates

[`LostUpdateTests.cs`](../tests/FailureModes.Tests/LostUpdateTests.cs)

Two requests load the same balance of 100. One withdraws 30, the other 50. Both save without an
error and the balance is 50, not 20: the second `SaveChanges` wrote a value computed from stale data.

A transaction around each request does not help at PostgreSQL's default isolation level, Read
Committed, because the second `UPDATE` only sets the value it was given.

**Fix 1: let the database do the arithmetic.**

```csharp
var updated = await db.Accounts
    .Where(x => x.Id == id && x.Balance >= amount)
    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Balance, x => x.Balance - amount));

if (updated == 0) { /* not found, or not enough money */ }
```

The condition and the write are one statement. `ExecuteUpdate` bypasses the change tracker, so
entities that are already loaded keep their old values.

**Fix 2: a concurrency token**, for when the rule needs the whole aggregate. With Npgsql, a `uint`
property marked `IsRowVersion()` maps to the `xmin` system column, so there is no column to add.
The losing save throws `DbUpdateConcurrencyException`.

The retry has to **reload and decide again**. Calling `SaveChanges` again on the same tracked entity
keeps the old token and fails again, which the test also shows.

**Choosing:** use the conditional update for counters, stock and balances. Use the token when
conflicts are rare. If many writers hit one row, optimistic retries mostly repeat work.

## 2. Duplicate delivery

[`IdempotentConsumerTests.cs`](../tests/FailureModes.Tests/IdempotentConsumerTests.cs)

RabbitMQ and Kafka consumers normally run at least once: if the consumer dies after its work but
before its acknowledgement, the message comes back. The usual first attempt is:

```csharp
if (await AlreadyProcessed(id)) return;
await DoTheWork();
await MarkProcessed(id);
```

Two overlapping deliveries both pass the check, and both pay.

**Fix:** insert the message ID under a primary key, in the **same transaction** as the work.

```sql
BEGIN;
INSERT INTO inbox VALUES (@id) ON CONFLICT DO NOTHING; -- 0 rows: a duplicate, so stop
UPDATE wallet SET balance = balance + 100;
COMMIT;
```

A concurrent duplicate waits on the insert until the first transaction ends. If that one commits,
the duplicate is skipped. If it rolls back, the claim disappears with it and redelivery works.

**Not covered:** effects outside the database. An email or a card payment cannot join this
transaction, so pass the message ID to the other system as an idempotency key. The inbox also grows,
so delete rows once they are older than the longest possible redelivery.

## 3. Outbox dispatchers

[`OutboxTests.cs`](../tests/FailureModes.Tests/OutboxTests.cs)

The outbox pattern saves an event in the same transaction as the state change, and a background
dispatcher publishes it. Run two instances with a plain `SELECT ... WHERE sent_at IS NULL` and both
read, then publish, the same batch.

**Fix:** `SELECT ... FOR UPDATE SKIP LOCKED`, keeping the transaction open until the rows are marked
as sent. The second dispatcher gets the next batch instead of the same one, without waiting.

**Not covered:**

- **Crashes.** If the process dies after publishing and before committing, the rows unlock and are
  published again. The third test shows this. The outbox prevents lost events, not duplicates, so
  consumers still need [section 2](#2-duplicate-delivery).
- **Ordering.** Parallel dispatchers can publish a later batch first. If order matters per
  aggregate, partition the work by aggregate ID or run one dispatcher.
- **Long transactions.** The locks last as long as publishing does. Keep batches small.

## 4. Cache stampede

[`CacheStampedeTests.cs`](../tests/FailureModes.Tests/CacheStampedeTests.cs)

A popular key expires. `IMemoryCache.GetOrCreateAsync` does not coordinate callers, so 50
concurrent misses run the factory 50 times, just when the database is busiest.

**Fix:** `HybridCache.GetOrCreateAsync` lets the first caller load and the others await its result:
one load instead of 50.

**Not covered:** the coordination is per process. Two instances make two loads, as the third test
shows. That is usually fine: load now grows with instances, not with requests. If one load is so
expensive that even this is too many, refresh it from a background job.

## 5. Redis locks

[`RedisLockTests.cs`](../tests/FailureModes.Tests/RedisLockTests.cs)

Worker A takes a lock with an expiry and then stalls. The lock expires and worker B takes it. A
finishes and deletes the key, which is now **B's** lock, and a third worker walks in.

**Fix:** store a unique owner token and release only if it matches. StackExchange.Redis does this
with `LockTakeAsync(key, token, expiry)` and `LockReleaseAsync(key, token)`.

**Not covered:** A never learned that it lost the lock and may still write. No release logic can
prevent that. If correctness depends on the lock, use a **fencing token**: every acquisition gets an
increasing number, and the protected resource rejects anything lower than the highest it has seen.
The resource must do the check. In SQL it is one more condition:

```sql
UPDATE report SET body = @body, fence = @token WHERE id = @id AND fence <= @token;
```

A useful question is what happens when two workers run at once. If the answer is "some wasted work",
a Redis lock is enough. If it is "corrupt data", put the guarantee in the database.

## 6. RabbitMQ: publishing and poison messages

[`RabbitMqTests.cs`](../tests/FailureModes.Tests/RabbitMqTests.cs)

**Publisher confirms do not mean that a queue received the message.** When no queue is bound for
the routing key, the broker drops the message and still confirms it. Publishing with
`mandatory: false` completes normally and the message is gone.

**Fix:** use both. With RabbitMQ.Client 7, turn on confirms with tracking and publish with
`mandatory: true`. An unroutable message then throws a `PublishException` whose `IsReturn` is true.

```csharp
var options = new CreateChannelOptions(
    publisherConfirmationsEnabled: true,
    publisherConfirmationTrackingEnabled: true);
await using var channel = await connection.CreateChannelAsync(options);
await channel.BasicPublishAsync(exchange, routingKey, mandatory: true, body: body);
```

**Requeueing a message that always fails loops forever on a classic queue.** The test stops after
200 deliveries only because it has a limit.

**Fix:** a quorum queue with `x-delivery-limit` and a dead-letter exchange. With a limit of 3 the
message is delivered four times, once plus three redeliveries, and is then dead-lettered.

**Not covered:** a delivery limit has no delay between attempts, so a dependency that is down for a
minute uses up every attempt at once. For that you need delayed retries, such as a retry queue with
a TTL. Alert on the dead-letter queue, because otherwise it only hides the failure.

## 7. Retry amplification

[`RetryAmplificationTests.cs`](../tests/FailureModes.Tests/RetryAmplificationTests.cs)

Three retries means four attempts. Put that in the gateway, the service and the HTTP client, and one
user request becomes 4 × 4 × 4 = 64 calls to a dependency that is already failing.

**Fix:** retry at **one** layer, normally the one next to the dependency, and add a circuit breaker
inside the retry so that it counts every attempt. In the test, 100 failing requests make 10 calls
instead of 400.

**Not covered:** the test uses no delay so that it runs quickly. Real retries need exponential
backoff with jitter, a total time limit, and only errors that are worth retrying. Never retry an
operation that is not idempotent.
