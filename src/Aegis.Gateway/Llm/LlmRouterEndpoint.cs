using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aegis.Gateway.Observability;
using Aegis.Gateway.Resilience;
using Aegis.Gateway.Security;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Aegis.Gateway.Llm;

public static class LlmRouterEndpoint
{
    public static async Task HandleChatCompletionsAsync(
        HttpContext context,
        IHttpClientFactory httpClientFactory,
        RedisTpmLimiter tpmLimiter,
        GatewayMetricsStore metrics,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("Aegis.LlmRouter");
        var ct = context.RequestAborted;

        if (context.Items["Aegis.VirtualKeyPolicy"] is not VirtualKeyPolicy policy)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var ms = new MemoryStream();
        await context.Request.Body.CopyToAsync(ms, ct);
        var requestBytes = ms.ToArray();

        var requestedModel = "chat-fast";
        var streamRequested = false;
        var maxTokens = 128;
        using (var reqDoc = JsonDocument.Parse(requestBytes))
        {
            var root = reqDoc.RootElement;
            if (root.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
            {
                requestedModel = mEl.GetString() ?? "chat-fast";
            }
            if (root.TryGetProperty("stream", out var sEl) && sEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                streamRequested = sEl.GetBoolean();
            }
            if (root.TryGetProperty("max_tokens", out var mtEl) && mtEl.TryGetInt32(out var parsedMax))
            {
                maxTokens = parsedMax;
            }
        }

        // OpenTelemetry GenAI semantic convention CLIENT span: "{gen_ai.operation.name} {gen_ai.request.model}"
        using var activity = AegisTelemetry.ActivitySource.StartActivity($"chat {requestedModel}", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("gen_ai.request.model", requestedModel);
        activity?.SetTag("gen_ai.prompt.version", "v1");
        activity?.SetTag("aegis.tenant.id", policy.TenantId);

        if (maxTokens <= 0 || maxTokens > policy.MaxTokensCap)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "max_tokens_exceeded",
                requested_max_tokens = maxTokens,
                max_tokens_cap = policy.MaxTokensCap
            }, ct);
            return;
        }

        var estimatedPromptTokens = Math.Max(16, requestBytes.Length / 4);
        var worstCaseTokens = estimatedPromptTokens + maxTokens;
        var reservation = await tpmLimiter.ReserveAsync(
            policy.TenantId, policy.TpmLimit, policy.BurstCapacity, worstCaseTokens);

        if (!reservation.Allowed)
        {
            metrics.IncrementTpmRejected();
            activity?.SetTag("aegis.policy.verdict", "DENIED");
            AegisTelemetry.RequestsTotal.Add(1,
                new KeyValuePair<string, object?>("model_group", requestedModel),
                new KeyValuePair<string, object?>("status_class", "4xx"));

            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = reservation.RetryAfterSeconds.ToString();
            await context.Response.WriteAsJsonAsync(new
            {
                error = "tpm_quota_exceeded",
                tenant = policy.TenantId,
                worst_case_tokens = worstCaseTokens,
                remaining_tokens = reservation.RemainingTokens,
                retry_after_seconds = reservation.RetryAfterSeconds
            }, ct);
            return;
        }

        var providerUsed = "llm-primary";
        var fallbackTriggered = false;
        HttpResponseMessage? upstreamResponse = null;
        var ttftWatch = Stopwatch.StartNew();

        try
        {
            upstreamResponse = await SendPostAsync(
                httpClientFactory.CreateClient("llm-primary"), requestBytes, ct);

            if ((int)upstreamResponse.StatusCode >= 500 || upstreamResponse.StatusCode == HttpStatusCode.TooManyRequests)
            {
                logger.LogWarning("Primary LLM returned HTTP {Status}; triggering fallback to llm-backup", (int)upstreamResponse.StatusCode);
                upstreamResponse.Dispose();
                upstreamResponse = null;
                fallbackTriggered = true;
            }
        }
        catch (Exception ex) when (ex is BrokenCircuitException or TimeoutRejectedException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Primary LLM failed ({Type}); failing over to llm-backup", ex.GetType().Name);
            fallbackTriggered = true;
        }

        if (fallbackTriggered)
        {
            metrics.IncrementFallback();
            providerUsed = "llm-backup";
            upstreamResponse = await SendPostAsync(
                httpClientFactory.CreateClient("llm-backup"), requestBytes, ct);
        }

        ttftWatch.Stop();
        activity?.SetTag("gen_ai.provider.name", providerUsed);
        activity?.SetTag("aegis.policy.verdict", fallbackTriggered ? "FALLBACK" : "ALLOWED");

        if (upstreamResponse is null)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "All upstream providers failed");
            AegisTelemetry.RequestsTotal.Add(1,
                new KeyValuePair<string, object?>("model_group", requestedModel),
                new KeyValuePair<string, object?>("status_class", "5xx"));
            await tpmLimiter.SettleAsync(policy.TenantId, worstCaseTokens, 0, policy.BurstCapacity);
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (upstreamResponse)
        {
            var statusCode = (int)upstreamResponse.StatusCode;
            var statusClass = statusCode >= 500 ? "5xx" : statusCode >= 400 ? "4xx" : "2xx";
            AegisTelemetry.RequestsTotal.Add(1,
                new KeyValuePair<string, object?>("model_group", requestedModel),
                new KeyValuePair<string, object?>("status_class", statusClass));
            AegisTelemetry.LlmTtftSeconds.Record(ttftWatch.Elapsed.TotalSeconds,
                new KeyValuePair<string, object?>("model_group", requestedModel),
                new KeyValuePair<string, object?>("provider", providerUsed));

            if (fallbackTriggered && statusCode < 400)
            {
                AegisTelemetry.FallbackSuccessTotal.Add(1,
                    new KeyValuePair<string, object?>("model_group", requestedModel));
            }

            var actualTokens = 0;
            try
            {
                context.Response.StatusCode = statusCode;
                context.Response.Headers["X-Aegis-Gateway"] = "AegisMCP";
                context.Response.Headers["X-Aegis-Provider-Used"] = providerUsed;
                context.Response.Headers["X-Aegis-Fallback-Triggered"] = fallbackTriggered ? "true" : "false";
                context.Response.Headers["X-Aegis-Tpm-Reserved"] = worstCaseTokens.ToString();

                if (!streamRequested)
                {
                    var bodyText = await upstreamResponse.Content.ReadAsStringAsync(ct);
                    actualTokens = TryExtractTotalTokens(bodyText) ?? estimatedPromptTokens;

                    var afterSettle = await tpmLimiter.SettleAsync(
                        policy.TenantId, worstCaseTokens, actualTokens, policy.BurstCapacity);

                    activity?.SetTag("gen_ai.usage.input_tokens", estimatedPromptTokens);
                    activity?.SetTag("gen_ai.usage.output_tokens", Math.Max(0, actualTokens - estimatedPromptTokens));
                    AegisTelemetry.TokensTotal.Add(actualTokens,
                        new KeyValuePair<string, object?>("tenant_id", policy.TenantId));

                    context.Response.Headers["X-Aegis-Tpm-Actual"] = actualTokens.ToString();
                    context.Response.Headers["X-Aegis-Tpm-Remaining"] = afterSettle.ToString();
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(bodyText, ct);
                }
                else
                {
                    context.Response.ContentType = "text/event-stream";
                    context.Response.Headers.CacheControl = "no-cache";

                    await using var stream = await upstreamResponse.Content.ReadAsStreamAsync(ct);
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    while (true)
                    {
                        var line = await reader.ReadLineAsync(ct);
                        if (line is null) break;

                        if (line.StartsWith("data: {", StringComparison.Ordinal))
                        {
                            var extracted = TryExtractTotalTokens(line[6..]);
                            if (extracted.HasValue) actualTokens = extracted.Value;
                        }

                        await context.Response.WriteAsync(line + "\n", ct);
                        await context.Response.Body.FlushAsync(ct);
                    }

                    if (actualTokens == 0) actualTokens = estimatedPromptTokens;
                    activity?.SetTag("gen_ai.usage.input_tokens", estimatedPromptTokens);
                    activity?.SetTag("gen_ai.usage.output_tokens", Math.Max(0, actualTokens - estimatedPromptTokens));
                    AegisTelemetry.TokensTotal.Add(actualTokens,
                        new KeyValuePair<string, object?>("tenant_id", policy.TenantId));

                    await tpmLimiter.SettleAsync(
                        policy.TenantId, worstCaseTokens, actualTokens, policy.BurstCapacity);
                }
            }
            catch
            {
                await tpmLimiter.SettleAsync(policy.TenantId, worstCaseTokens, actualTokens, policy.BurstCapacity);
                throw;
            }
        }
    }

    private static Task<HttpResponseMessage> SendPostAsync(HttpClient client, byte[] body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new ByteArrayContent(body)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static int? TryExtractTotalTokens(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("usage", out var usage) &&
                usage.ValueKind == JsonValueKind.Object &&
                usage.TryGetProperty("total_tokens", out var total) &&
                total.TryGetInt32(out var val))
            {
                return val;
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }
}