using System.Diagnostics;
using Aegis.Gateway.Observability;

namespace Aegis.Gateway.Resilience;

public sealed class AdaptiveConcurrencyMiddleware(
    RequestDelegate next,
    VegasConcurrencyRegistry registry,
    GatewayMetricsStore metrics,
    ILogger<AdaptiveConcurrencyMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        string? dependency = null;
        if (context.Request.Path.StartsWithSegments("/v1/chat")) dependency = "llm-chat";
        else if (context.Request.Path.StartsWithSegments("/mcp")) dependency = "mcp-tools";

        if (dependency is null)
        {
            await next(context);
            return;
        }

        var rawPriority = context.Request.Headers["X-Aegis-Priority"].ToString();
        var priorityTier = rawPriority is "Tier-0" or "Tier-1" or "Tier-2" ? rawPriority : "Tier-1";
        var limiter = registry.GetOrCreate(dependency);

        if (!limiter.TryAcquire(priorityTier, out var inFlight, out var currentLimit))
        {
            metrics.IncrementLoadShed(priorityTier);
            AegisTelemetry.LoadShedTotal.Add(1,
                new KeyValuePair<string, object?>("priority_tier", priorityTier),
                new KeyValuePair<string, object?>("dependency", dependency));

            var jitterSeconds = Random.Shared.Next(1, 4);
            logger.LogWarning(
                "Load shed {Tier} request on {Dependency}: inFlight={InFlight}, limit={Limit}",
                priorityTier, dependency, inFlight, currentLimit);

            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = jitterSeconds.ToString();
            context.Response.Headers["X-Aegis-Shed-Reason"] = "priority_concurrency_limit";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "load_shed",
                priority_tier = priorityTier,
                dependency,
                in_flight = inFlight,
                adaptive_limit = currentLimit,
                retry_after_seconds = jitterSeconds
            });
            return;
        }

        var sw = Stopwatch.StartNew();
        var overloadFailure = false;
        try
        {
            await next(context);
            overloadFailure = context.Response.StatusCode >= 500;
        }
        catch
        {
            overloadFailure = true;
            throw;
        }
        finally
        {
            sw.Stop();
            limiter.Release(sw.Elapsed.TotalMilliseconds, overloadFailure);
        }
    }
}