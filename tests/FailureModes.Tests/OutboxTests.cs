using Npgsql;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#3-outbox-dispatchers</summary>
public sealed class OutboxTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Select = "SELECT id FROM outbox WHERE sent_at IS NULL ORDER BY id LIMIT 10";

    [Fact]
    public async Task Broken_two_dispatchers_publish_the_same_batch()
    {
        await using var db = await SeedAsync();
        await using var first = await Dispatcher.StartAsync(db, Select);
        await using var second = await Dispatcher.StartAsync(db, Select);

        Assert.Equal(first.Batch, second.Batch);
    }

    [Fact]
    public async Task Fixed_by_locking_rows_and_skipping_locked_ones()
    {
        await using var db = await SeedAsync();
        await using var first = await Dispatcher.StartAsync(db, Select + " FOR UPDATE SKIP LOCKED");
        await using var second = await Dispatcher.StartAsync(db, Select + " FOR UPDATE SKIP LOCKED");

        Assert.Equal(10, first.Batch.Count);
        Assert.Equal(10, second.Batch.Count);
        Assert.Empty(first.Batch.Intersect(second.Batch));
    }

    [Fact]
    public async Task Still_at_least_once_a_crash_after_publishing_republishes_the_batch()
    {
        await using var db = await SeedAsync();
        List<int> published;
        await using (var crashing = await Dispatcher.StartAsync(db, Select + " FOR UPDATE SKIP LOCKED"))
        {
            published = crashing.Batch; // Published to the broker, then the process dies before commit.
        }

        await using var next = await Dispatcher.StartAsync(db, Select + " FOR UPDATE SKIP LOCKED");
        Assert.Equal(published, next.Batch);
    }

    private async Task<NpgsqlDataSource> SeedAsync()
    {
        var db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await using var command = db.CreateCommand(
            "CREATE TABLE outbox (id int PRIMARY KEY, sent_at timestamptz); INSERT INTO outbox SELECT generate_series(1, 20)");
        await command.ExecuteNonQueryAsync();
        return db;
    }

    private sealed class Dispatcher(NpgsqlConnection connection, NpgsqlTransaction transaction, List<int> batch) : IAsyncDisposable
    {
        public List<int> Batch { get; } = batch;

        public static async Task<Dispatcher> StartAsync(NpgsqlDataSource db, string sql)
        {
            var connection = await db.OpenConnectionAsync();
            var transaction = await connection.BeginTransactionAsync();
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await using var reader = await command.ExecuteReaderAsync();
            var batch = new List<int>();
            while (await reader.ReadAsync())
            {
                batch.Add(reader.GetInt32(0));
            }

            return new Dispatcher(connection, transaction, batch);
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
