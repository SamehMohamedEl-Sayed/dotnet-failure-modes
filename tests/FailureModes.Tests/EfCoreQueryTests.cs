using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit.Abstractions;

namespace FailureModes.Tests;

/// <summary>docs/ef-core-queries.md. Counts round trips and rows, which do not depend on the machine.</summary>
public sealed class EfCoreQueryTests(PostgresFixture postgres, ITestOutputHelper output) : IClassFixture<PostgresFixture>
{
    private const int Orders = 20, Lines = 10, Notes = 10;

    [Fact]
    public async Task Broken_loading_children_in_a_loop_costs_one_round_trip_per_parent()
    {
        var (connection, meter) = await SeedAsync();
        await using var db = new ShopContext(connection, meter);

        foreach (var order in await db.Orders.AsNoTracking().ToListAsync())
        {
            await db.Lines.AsNoTracking().Where(x => x.OrderId == order.Id).ToListAsync();
        }

        Assert.Equal((1 + Orders, Orders + (Orders * Lines)), (meter.Commands, await meter.CountRowsAsync(connection)));
    }

    [Fact]
    public async Task Fixed_by_projecting_exactly_what_is_needed_in_one_query()
    {
        var (connection, meter) = await SeedAsync();
        await using var db = new ShopContext(connection, meter);

        var totals = await db.Orders.Select(x => new { x.Id, Total = x.Lines.Sum(l => l.Quantity) }).ToListAsync();

        Assert.Equal(Orders, totals.Count);
        Assert.Equal((1, Orders), (meter.Commands, await meter.CountRowsAsync(connection)));
    }

    [Fact]
    public async Task Broken_including_two_collections_multiplies_the_rows()
    {
        var (connection, meter) = await SeedAsync();
        await using var db = new ShopContext(connection, meter);

        await db.Orders.AsNoTracking().Include(x => x.Lines).Include(x => x.Notes).ToListAsync();

        Assert.Equal((1, Orders * Lines * Notes), (meter.Commands, await meter.CountRowsAsync(connection))); // 2,000 rows for 420 entities.
    }

    [Fact]
    public async Task Fixed_by_a_split_query_which_adds_the_rows_instead()
    {
        var (connection, meter) = await SeedAsync();
        await using var db = new ShopContext(connection, meter);

        await db.Orders.AsNoTracking().AsSplitQuery().Include(x => x.Lines).Include(x => x.Notes).ToListAsync();

        Assert.Equal((3, Orders + (Orders * Lines) + (Orders * Notes)), (meter.Commands, await meter.CountRowsAsync(connection)));
    }

    [Fact]
    public async Task Broken_offset_paging_skips_a_row_when_an_earlier_one_is_deleted()
    {
        var (connection, meter) = await SeedAsync();
        await using var db = new ShopContext(connection, meter);

        var firstPage = await db.Orders.OrderBy(x => x.Id).Take(5).Select(x => x.Id).ToListAsync();
        await db.Orders.Where(x => x.Id == 1).ExecuteDeleteAsync();
        var secondPage = await db.Orders.OrderBy(x => x.Id).Skip(5).Take(5).Select(x => x.Id).ToListAsync();

        Assert.Equal([1, 2, 3, 4, 5], firstPage);
        Assert.Equal([7, 8, 9, 10, 11], secondPage); // Order 6 is never shown.
    }

    [Fact]
    public async Task Fixed_by_keyset_paging_which_continues_after_the_last_row_seen()
    {
        var (connection, meter) = await SeedAsync();
        await using var db = new ShopContext(connection, meter);

        var firstPage = await db.Orders.OrderBy(x => x.Id).Take(5).Select(x => x.Id).ToListAsync();
        await db.Orders.Where(x => x.Id == 1).ExecuteDeleteAsync();
        var last = firstPage[^1];
        var secondPage = await db.Orders.Where(x => x.Id > last).OrderBy(x => x.Id).Take(5).Select(x => x.Id).ToListAsync();

        Assert.Equal([6, 7, 8, 9, 10], secondPage);
    }

    [Fact]
    public async Task Deep_offset_reads_every_skipped_row_and_keyset_does_not()
    {
        await using var db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await using (var seed = db.CreateCommand(
            "CREATE TABLE big (id int PRIMARY KEY, payload text); INSERT INTO big SELECT g, repeat('x', 100) FROM generate_series(1, 200000) g; ANALYZE big"))
        {
            await seed.ExecuteNonQueryAsync();
        }

        var offset = await RowsScannedAsync(db, "SELECT * FROM big ORDER BY id LIMIT 20 OFFSET 150000");
        var keyset = await RowsScannedAsync(db, "SELECT * FROM big WHERE id > 150000 ORDER BY id LIMIT 20");
        output.WriteLine($"offset scanned {offset} rows, keyset scanned {keyset} rows");

        Assert.Equal(150_020, offset);
        Assert.Equal(20, keyset);
    }

    private static async Task<int> RowsScannedAsync(NpgsqlDataSource db, string sql)
    {
        await using var command = db.CreateCommand($"EXPLAIN (ANALYZE, FORMAT JSON) {sql}");
        using var plan = System.Text.Json.JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        var scan = plan.RootElement[0].GetProperty("Plan").GetProperty("Plans")[0];
        return (int)scan.GetProperty("Actual Rows").GetDouble();
    }

    private async Task<(string Connection, Meter Meter)> SeedAsync()
    {
        var connection = await postgres.CreateDatabaseAsync();
        await using var db = new ShopContext(connection, new Meter());
        await db.Database.EnsureCreatedAsync();
        for (var i = 1; i <= Orders; i++)
        {
            db.Orders.Add(new Order
            {
                Id = i,
                Lines = [.. Enumerable.Range(1, Lines).Select(q => new Line { Quantity = q })],
                Notes = [.. Enumerable.Range(1, Notes).Select(n => new Note { Text = $"note {n}" })],
            });
        }

        await db.SaveChangesAsync();
        return (connection, new Meter());
    }

    /// <summary>
    /// Captures every command EF Core sends, then replays them to count the rows the database returns.
    /// EF Core's own ReadCount is not used because it leaves out the child readers of a split query.
    /// </summary>
    private sealed class Meter : DbCommandInterceptor
    {
        private readonly List<NpgsqlCommand> _sent = [];

        public int Commands => _sent.Count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _sent.Add(((NpgsqlCommand)command).Clone());
            return ValueTask.FromResult(result);
        }

        public async Task<int> CountRowsAsync(string connectionString)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var rows = 0;
            foreach (var command in _sent)
            {
                command.Connection = connection;
                command.Transaction = null;
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    rows++;
                }
            }

            return rows;
        }
    }

    private sealed class Order
    {
        public int Id { get; set; }
        public List<Line> Lines { get; set; } = [];
        public List<Note> Notes { get; set; } = [];
    }

    private sealed class Line
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public int Quantity { get; set; }
    }

    private sealed class Note
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public required string Text { get; set; }
    }

    private sealed class ShopContext(string connection, Meter meter) : DbContext
    {
        public DbSet<Order> Orders => Set<Order>();
        public DbSet<Line> Lines => Set<Line>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) => options
            .UseNpgsql(connection)
            .AddInterceptors(meter)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.MultipleCollectionIncludeWarning));
    }
}
