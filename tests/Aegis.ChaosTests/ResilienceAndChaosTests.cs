using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Aegis.Gateway.Resilience;
using DotNet.Testcontainers.Builders;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Testcontainers.Toxiproxy;
using Xunit;

namespace Aegis.ChaosTests;

public sealed class ResilienceAndChaosTests
{
    [Fact]
    public void VegasLimiter_ShedsTier2AtHalfCapacity_WhileTier0StaysAdmitted()
    {
        var limiter = new VegasConcurrencyLimiter("llm-chat", initialLimit: 10, minLimit: 4, maxLimit: 100);

        // Tier-2 cap is 50% of 10 = 5 slots
        for (var i = 0; i < 5; i++)
        {
            Assert.True(limiter.TryAcquire("Tier-2", out _, out _));
        }

        // 6th Tier-2 request MUST be shed immediately
        Assert.False(limiter.TryAcquire("Tier-2", out var inFlight, out var limit));
        Assert.Equal(5, inFlight);
        Assert.Equal(10, limit);

        // Critical Tier-0 interactive request MUST still be admitted (up to 100% = 10 slots)
        Assert.True(limiter.TryAcquire("Tier-0", out _, out _));
    }

    [Fact]
    public void VegasLimiter_ReducesLimitMultiplicatively_OnOverloadFailures()
    {
        var limiter = new VegasConcurrencyLimiter("llm-chat", initialLimit: 40, minLimit: 8, maxLimit: 200);

        Assert.True(limiter.TryAcquire("Tier-0", out _, out _));
        limiter.Release(rttMs: 10, isOverloadFailure: false, forceWindowEvaluation: true);
        Assert.Equal(41, limiter.CurrentLimit); // Healthy window -> additive increase (+1)

        Assert.True(limiter.TryAcquire("Tier-0", out _, out _));
        limiter.Release(rttMs: 1200, isOverloadFailure: true, forceWindowEvaluation: true);
        Assert.Equal(34, limiter.CurrentLimit); // Overload -> multiplicative decrease (floor(41 * 0.85) = 34)
    }

    [Fact]
    public async Task Toxiproxy_LatencyToxic_TripsAttemptTimeout_AndOpensCircuitBreaker()
    {
        await using var network = new NetworkBuilder().Build();
        await network.CreateAsync();

        await using var upstream = new ContainerBuilder("testcontainers/helloworld:1.3.0")
            .WithNetwork(network)
            .WithNetworkAliases("upstream")
            .WithPortBinding(8080, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8080)))
            .Build();

        await using var toxiproxy = new ToxiproxyBuilder("ghcr.io/shopify/toxiproxy:2.12.0")
            .WithNetwork(network)
            .Build();

        await upstream.StartAsync();
        await toxiproxy.StartAsync();

        using var controlClient = new HttpClient
        {
            BaseAddress = new Uri($"http://{toxiproxy.Hostname}:{toxiproxy.GetMappedPublicPort(8474)}")
        };
        using var dataClient = new HttpClient
        {
            BaseAddress = new Uri($"http://{toxiproxy.Hostname}:{toxiproxy.GetMappedPublicPort(8666)}"),
            Timeout = Timeout.InfiniteTimeSpan
        };

        // 1. Register Toxiproxy route: 8666 -> upstream:8080
        var createProxyResp = await controlClient.PostAsJsonAsync("/proxies", new
        {
            name = "upstream",
            listen = "0.0.0.0:8666",
            upstream = "upstream:8080",
            enabled = true
        });
        createProxyResp.EnsureSuccessStatusCode();

        // 2. Always prove the clean no-toxic path works first
        var cleanResp = await dataClient.GetAsync("/uuid");
        Assert.Equal(HttpStatusCode.OK, cleanResp.StatusCode);

        // 3. Build Polly v8 pipeline matching AegisMCP's Circuit Breaker -> Attempt Timeout order
        var pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
            {
                FailureRatio = 0.5,
                MinimumThroughput = 2,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(15),
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .Handle<TimeoutRejectedException>()
                    .Handle<HttpRequestException>()
            })
            .AddTimeout(TimeSpan.FromMilliseconds(500))
            .Build();

        // 4. Inject a 1,500 ms downstream latency toxic via Toxiproxy API
        var toxicResp = await controlClient.PostAsJsonAsync("/proxies/upstream/toxics", new
        {
            name = "slow_downstream",
            type = "latency",
            stream = "downstream",
            toxicity = 1.0,
            attributes = new { latency = 1500, jitter = 0 }
        });
        toxicResp.EnsureSuccessStatusCode();

        // 5. Two stalled calls hit the 500 ms attempt timeout and trip the circuit breaker
        await Assert.ThrowsAsync<TimeoutRejectedException>(async () =>
            await pipeline.ExecuteAsync(async ct => await dataClient.GetAsync("/uuid", ct)));

        await Assert.ThrowsAsync<TimeoutRejectedException>(async () =>
            await pipeline.ExecuteAsync(async ct => await dataClient.GetAsync("/uuid", ct)));

        // 6. Third call MUST fail fast (< 100 ms) with BrokenCircuitException without touching network
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<BrokenCircuitException>(async () =>
            await pipeline.ExecuteAsync(async ct => await dataClient.GetAsync("/uuid", ct)));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 150, $"Expected fast-fail from open breaker, took {sw.ElapsedMilliseconds} ms");

        // 7. Remove toxic and verify underlying upstream recovers cleanly
        var delResp = await controlClient.DeleteAsync("/proxies/upstream/toxics/slow_downstream");
        delResp.EnsureSuccessStatusCode();

        var recoveredResp = await dataClient.GetAsync("/uuid");
        Assert.Equal(HttpStatusCode.OK, recoveredResp.StatusCode);
    }
}