using StackExchange.Redis;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#5-redis-locks</summary>
public sealed class RedisLockTests(RedisFixture redis) : IClassFixture<RedisFixture>
{
    private readonly IDatabase _db = redis.Connection.GetDatabase();

    [Fact]
    public async Task Broken_deleting_the_key_releases_somebody_elses_lock()
    {
        var key = await AcquireThenExpireThenReacquireAsync();

        await _db.KeyDeleteAsync(key); // Worker A finishes late and "releases its lock".

        Assert.True(await _db.LockTakeAsync(key, "worker-c", TimeSpan.FromMinutes(1))); // B still believes it holds it.
    }

    [Fact]
    public async Task Fixed_by_releasing_only_with_the_owners_token()
    {
        var key = await AcquireThenExpireThenReacquireAsync();

        Assert.False(await _db.LockReleaseAsync(key, "worker-a"));

        Assert.False(await _db.LockTakeAsync(key, "worker-c", TimeSpan.FromMinutes(1)));
        Assert.Equal("worker-b", await _db.LockQueryAsync(key));
    }

    [Fact]
    public async Task A_correct_release_is_not_enough_the_resource_must_reject_stale_holders()
    {
        // Each acquisition also takes a number that only goes up, and the resource remembers the highest it has seen.
        var counter = (RedisKey)$"fence:{Guid.NewGuid()}";
        var tokenA = await _db.StringIncrementAsync(counter);
        var tokenB = await _db.StringIncrementAsync(counter); // A's lease ran out during a pause; B took over.
        var resource = new FencedResource();

        Assert.True(resource.TryWrite(tokenB, "from B"));
        Assert.False(resource.TryWrite(tokenA, "from A")); // A wakes up and still thinks it holds the lock.
        Assert.Equal("from B", resource.Value);
    }

    private async Task<RedisKey> AcquireThenExpireThenReacquireAsync()
    {
        var key = (RedisKey)$"lock:{Guid.NewGuid()}";
        Assert.True(await _db.LockTakeAsync(key, "worker-a", TimeSpan.FromMilliseconds(50)));
        while (!await _db.LockTakeAsync(key, "worker-b", TimeSpan.FromMinutes(1)))
        {
            await Task.Delay(10);
        }

        return key;
    }

    private sealed class FencedResource
    {
        private long _highest;

        public string? Value { get; private set; }

        public bool TryWrite(long token, string value)
        {
            if (token < _highest)
            {
                return false;
            }

            (_highest, Value) = (token, value);
            return true;
        }
    }
}
