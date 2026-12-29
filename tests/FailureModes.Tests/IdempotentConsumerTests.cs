using Npgsql;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#2-duplicate-delivery</summary>
public sealed class IdempotentConsumerTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Broken_check_then_act_pays_twice_when_duplicates_overlap()
    {
        await using var db = await SeedAsync();
        var bothChecked = new Barrier(2);
        var id = Guid.NewGuid();

        await Task.WhenAll(Task.Run(() => Handle()), Task.Run(() => Handle()));

        Assert.Equal(200m, await ScalarAsync(db, "SELECT balance FROM wallet"));

        async Task Handle()
        {
            var seen = (long)(await ScalarAsync(db, $"SELECT count(*) FROM inbox WHERE id = '{id}'"))! > 0;
            Assert.True(bothChecked.SignalAndWait(TimeSpan.FromSeconds(10)));
            if (seen)
            {
                return;
            }

            await using var connection = await db.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            // No unique key on this inbox, so nothing stops the second insert.
            await ExecuteAsync(connection, $"INSERT INTO inbox VALUES ('{id}'); UPDATE wallet SET balance = balance + 100");
            await transaction.CommitAsync();
        }
    }

    [Fact]
    public async Task Fixed_by_claiming_the_message_id_in_the_same_transaction()
    {
        await using var db = await SeedAsync();
        await using (var setup = await db.OpenConnectionAsync())
        {
            await ExecuteAsync(setup, "ALTER TABLE inbox ADD PRIMARY KEY (id)");
        }

        var id = Guid.NewGuid();
        var handled = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => HandleOnceAsync(db, id, fail: false)));

        Assert.Single(handled, x => x);
        Assert.Equal(100m, await ScalarAsync(db, "SELECT balance FROM wallet"));
    }

    [Fact]
    public async Task A_failed_attempt_releases_the_claim_so_redelivery_still_works()
    {
        await using var db = await SeedAsync();
        await using (var setup = await db.OpenConnectionAsync())
        {
            await ExecuteAsync(setup, "ALTER TABLE inbox ADD PRIMARY KEY (id)");
        }

        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => HandleOnceAsync(db, id, fail: true));
        Assert.Equal(0m, await ScalarAsync(db, "SELECT balance FROM wallet"));

        Assert.True(await HandleOnceAsync(db, id, fail: false));
        Assert.Equal(100m, await ScalarAsync(db, "SELECT balance FROM wallet"));
    }

    private static async Task<bool> HandleOnceAsync(NpgsqlDataSource db, Guid id, bool fail)
    {
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        // A concurrent duplicate blocks here until the first transaction commits or rolls back.
        if (await ExecuteAsync(connection, $"INSERT INTO inbox VALUES ('{id}') ON CONFLICT DO NOTHING") == 0)
        {
            return false;
        }

        await ExecuteAsync(connection, "UPDATE wallet SET balance = balance + 100");
        if (fail)
        {
            throw new InvalidOperationException("The handler crashed before committing.");
        }

        await transaction.CommitAsync();
        return true;
    }

    private async Task<NpgsqlDataSource> SeedAsync()
    {
        var db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await using var connection = await db.OpenConnectionAsync();
        await ExecuteAsync(connection, "CREATE TABLE inbox (id uuid); CREATE TABLE wallet (balance numeric); INSERT INTO wallet VALUES (0)");
        return db;
    }

    private static async Task<object?> ScalarAsync(NpgsqlDataSource db, string sql)
    {
        await using var command = db.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync();
    }
}
