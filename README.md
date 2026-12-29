# .NET failure modes, with tests

Common ways a .NET backend goes wrong under concurrency, redelivery and load. Each one has
a test that **reproduces the failure** and a test that **shows the fix**, running against real
PostgreSQL, Redis and RabbitMQ containers.

If a claim in the guides stops being true, a test fails.

| Failure | What the test shows | Fix |
| --- | --- | --- |
| [Lost update](docs/distributed-failures.md#1-lost-updates) | 80 is withdrawn from 100 and 50 is left | Conditional `ExecuteUpdate`, or a row version with a reloading retry |
| [Duplicate delivery](docs/distributed-failures.md#2-duplicate-delivery) | "Have I seen this message?" pays twice | Claim the message ID in the same transaction |
| [Outbox dispatchers](docs/distributed-failures.md#3-outbox-dispatchers) | Two instances publish the same batch | `FOR UPDATE SKIP LOCKED`, and consumers that still expect duplicates |
| [Cache stampede](docs/distributed-failures.md#4-cache-stampede) | 50 concurrent misses make 50 database calls | `HybridCache`: one call per process |
| [Redis locks](docs/distributed-failures.md#5-redis-locks) | A late worker releases another worker's lock | Release by token, and fence the resource |
| [RabbitMQ](docs/distributed-failures.md#6-rabbitmq-publishing-and-poison-messages) | A confirmed message is lost; a poison message loops forever | `mandatory` with confirms; a quorum queue delivery limit |
| [Retry amplification](docs/distributed-failures.md#7-retry-amplification) | One user request becomes 64 calls | Retry at one layer, behind a circuit breaker |
| [EF Core queries](docs/ef-core-queries.md) | N+1, multiplied rows, pages that skip data | Projection, split queries, keyset paging |

## Run it

You need the .NET 10 SDK and Docker.

```bash
dotnet test tests/FailureModes.Tests
```

To run one topic:

```bash
dotnet test tests/FailureModes.Tests --filter "FullyQualifiedName~Outbox"
```

Tests whose names start with `Broken_` pass when the failure happens. They are there so you can
see it, change it and check your own fix.

## Scope

These are small lab reproductions, not production case studies. They assert counts such as
queries, rows and deliveries rather than timings, so the results do not depend on your machine.

Found a mistake, or a failure mode worth adding? Open an issue with a failing test if you can.

## License

[MIT](LICENSE)
