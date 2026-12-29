using Microsoft.EntityFrameworkCore;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#1-lost-updates</summary>
public sealed class LostUpdateTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Broken_read_modify_write_loses_one_of_two_withdrawals()
    {
        var connection = await SeedAsync();
        await using var first = new BankContext(connection);
        await using var second = new BankContext(connection);

        // Both requests read 100 before either one writes.
        var a = await first.Accounts.SingleAsync();
        var b = await second.Accounts.SingleAsync();
        a.Balance -= 30;
        b.Balance -= 50;
        await first.SaveChangesAsync();
        await second.SaveChangesAsync();

        Assert.Equal(50, await BalanceAsync(connection)); // 80 was withdrawn, so this should be 20.
    }

    [Fact]
    public async Task Fixed_by_an_atomic_conditional_update()
    {
        var connection = await SeedAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var db = new BankContext(connection);
            return await db.Accounts
                .Where(x => x.Id == 1 && x.Balance >= 30)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Balance, x => x.Balance - 30));
        }));

        Assert.Equal(3, results.Sum()); // 100 only covers three withdrawals of 30.
        Assert.Equal(10, await BalanceAsync(connection));
    }

    [Fact]
    public async Task Fixed_by_a_concurrency_token_and_a_retry_that_reloads()
    {
        var connection = await SeedAsync();
        await using var first = new VersionedBankContext(connection);
        await using var second = new VersionedBankContext(connection);

        (await first.Accounts.SingleAsync()).Balance -= 30;
        (await second.Accounts.SingleAsync()).Balance -= 50;
        await first.SaveChangesAsync();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());

        // The retry must start from fresh state. Saving the same tracked entity again fails again.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
        second.ChangeTracker.Clear();
        (await second.Accounts.SingleAsync()).Balance -= 50;
        await second.SaveChangesAsync();

        Assert.Equal(20, await BalanceAsync(connection));
    }

    private async Task<string> SeedAsync()
    {
        var connection = await postgres.CreateDatabaseAsync();
        await using var db = new BankContext(connection);
        await db.Database.EnsureCreatedAsync();
        db.Accounts.Add(new Account { Id = 1, Balance = 100 });
        await db.SaveChangesAsync();
        return connection;
    }

    private static async Task<decimal> BalanceAsync(string connection)
    {
        await using var db = new BankContext(connection);
        return await db.Accounts.Select(x => x.Balance).SingleAsync();
    }

    private sealed class Account
    {
        public int Id { get; set; }
        public decimal Balance { get; set; }
        public uint Version { get; set; }
    }

    private class BankContext(string connection) : DbContext
    {
        public DbSet<Account> Accounts => Set<Account>();

        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseNpgsql(connection);

        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Account>().Ignore(x => x.Version);
    }

    private sealed class VersionedBankContext(string connection) : BankContext(connection)
    {
        // On PostgreSQL a uint row version maps to the xmin system column, so no schema change is needed.
        protected override void OnModelCreating(ModelBuilder model) =>
            model.Entity<Account>().Property(x => x.Version).IsRowVersion();
    }
}
