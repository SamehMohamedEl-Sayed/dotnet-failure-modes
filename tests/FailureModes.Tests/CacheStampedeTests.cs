using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#4-cache-stampede</summary>
public sealed class CacheStampedeTests
{
    private const int Callers = 50;

    [Fact]
    public async Task Broken_IMemoryCache_runs_the_factory_for_every_concurrent_miss()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var source = new SlowSource();

        var calls = Enumerable.Range(0, Callers)
            .Select(_ => cache.GetOrCreateAsync("price", _ => source.LoadAsync()))
            .ToArray();
        source.Release();
        await Task.WhenAll(calls);

        Assert.Equal(Callers, source.Loads);
    }

    [Fact]
    public async Task Fixed_by_HybridCache_which_shares_one_load()
    {
        await using var services = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        var cache = services.GetRequiredService<HybridCache>();
        var source = new SlowSource();

        var calls = Enumerable.Range(0, Callers)
            .Select(_ => cache.GetOrCreateAsync("price", async _ => await source.LoadAsync()).AsTask())
            .ToArray();
        source.Release();
        await Task.WhenAll(calls);

        Assert.Equal(1, source.Loads);
    }

    [Fact]
    public async Task HybridCache_protects_one_process_so_each_instance_still_loads_once()
    {
        await using var one = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        await using var two = new ServiceCollection().AddHybridCache().Services.BuildServiceProvider();
        var source = new SlowSource();

        var calls = new[] { one, two }
            .SelectMany(s => Enumerable.Range(0, Callers).Select(_ => s))
            .Select(s => s.GetRequiredService<HybridCache>().GetOrCreateAsync("price", async _ => await source.LoadAsync()).AsTask())
            .ToArray();
        source.Release();
        await Task.WhenAll(calls);

        Assert.Equal(2, source.Loads);
    }

    private sealed class SlowSource
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _loads;

        public int Loads => _loads;

        public void Release() => _gate.SetResult();

        public async Task<int> LoadAsync()
        {
            Interlocked.Increment(ref _loads);
            await _gate.Task;
            return 42;
        }
    }
}
