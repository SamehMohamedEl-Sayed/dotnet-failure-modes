using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;

namespace FailureModes.Tests;

/// <summary>docs/distributed-failures.md#7-retry-amplification</summary>
public sealed class RetryAmplificationTests
{
    [Fact]
    public async Task Broken_retries_at_three_layers_multiply()
    {
        var calls = 0;
        var gateway = Retry();
        var service = Retry();
        var client = Retry();

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await gateway.ExecuteAsync(async t1 =>
                await service.ExecuteAsync(async t2 =>
                    await client.ExecuteAsync(_ => Fail(ref calls), t2), t1)));

        Assert.Equal(64, calls); // Three retries is four attempts, and 4 x 4 x 4 = 64 for one user request.
    }

    [Fact]
    public async Task Fixed_by_retrying_at_one_layer_behind_a_circuit_breaker()
    {
        var calls = 0;
        var client = new ResiliencePipelineBuilder()
            .AddRetry(Options())
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                MinimumThroughput = 10,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(30),
                ShouldHandle = new PredicateBuilder().Handle<HttpRequestException>(),
            })
            .Build();

        for (var request = 0; request < 100; request++)
        {
            await Assert.ThrowsAnyAsync<Exception>(async () => await client.ExecuteAsync(_ => Fail(ref calls)));
        }

        Assert.Equal(10, calls); // 100 failing requests would otherwise make 400 calls.
    }

    private static ValueTask Fail(ref int calls)
    {
        calls++;
        return ValueTask.FromException(new HttpRequestException("503"));
    }

    private static ResiliencePipeline Retry() => new ResiliencePipelineBuilder().AddRetry(Options()).Build();

    // No delay keeps the test fast. Production retries need exponential backoff and jitter.
    private static RetryStrategyOptions Options() => new()
    {
        MaxRetryAttempts = 3,
        Delay = TimeSpan.Zero,
        ShouldHandle = new PredicateBuilder().Handle<HttpRequestException>(),
    };
}
