# EF Core queries: counting what they cost

Query timings change with the machine, the data and the cache. Round trips and rows do not, so these
tests capture each command with a `DbCommandInterceptor` and replay it to count its rows. The code is in
[`EfCoreQueryTests.cs`](../tests/FailureModes.Tests/EfCoreQueryTests.cs).

The data is 20 orders, each with 10 lines and 10 notes. The provider is Npgsql with EF Core 10.

| Query | Round trips | Rows read |
| --- | ---: | ---: |
| Load orders, then the lines of each in a loop | 21 | 220 |
| Project order ID and total quantity | 1 | 20 |
| `Include` lines and notes | 1 | 2,000 |
| The same with `AsSplitQuery` | 3 | 420 |

## N+1 queries

A query inside a loop costs one round trip per parent. At 1 ms of network latency, 20 orders waste
20 ms and 2,000 orders waste two seconds, however fast each query is. Lazy loading does the same
thing without a visible query.

Project what the caller needs instead. The database adds up the lines, and nothing is tracked:

```csharp
var totals = await db.Orders
    .Select(x => new { x.Id, Total = x.Lines.Sum(l => l.Quantity) })
    .ToListAsync();
```

## Two collection includes multiply

One SQL result has to pair every line with every note, so 10 lines and 10 notes become 100 rows per
order: 2,000 rows for 420 entities. EF Core logs `MultipleCollectionIncludeWarning` for this. The
order's own columns are repeated on every row, so wide parents make it worse.

`AsSplitQuery()` sends one query per collection, and the counts add up instead of multiplying.

The trade-off is consistency and latency. The queries run separately, so another transaction can
change data between them. Use a snapshot or repeatable read transaction if that matters. With one
collection, or very small ones, a single query is usually better.

## Offset paging

`Skip(n).Take(m)` has two problems.

**It can miss rows.** Read page 1 (orders 1 to 5), delete order 1, then read page 2. Everything has
moved up by one, page 2 starts at order 7, and nobody ever sees order 6. Inserts cause repeats in
the same way.

**It reads what it skips.** On a table of 200,000 rows, `EXPLAIN ANALYZE` shows:

| Query | Rows scanned to return 20 |
| --- | ---: |
| `ORDER BY id LIMIT 20 OFFSET 150000` | 150,020 |
| `WHERE id > 150000 ORDER BY id LIMIT 20` | 20 |

Keyset paging continues after the last row seen:

```csharp
var page = await db.Orders
    .Where(x => x.Id > lastSeenId)
    .OrderBy(x => x.Id)
    .Take(pageSize)
    .ToListAsync();
```

It needs a unique ordering, so add the key as a tie-breaker when you sort by something like a date,
and an index that matches it. It cannot jump to page 73. Offset paging is fine for small tables and
for admin screens that need page numbers.

## Checklist

- Log or count queries per request, and look at any endpoint that runs more than a few.
- Project to a DTO for reads. Load entities when you are going to change them.
- Use `AsNoTracking()` when you need entities but will not save them.
- Never page without an `OrderBy` on something unique.
- Check the plan with realistic data volumes, because an empty development database hides all of this.
