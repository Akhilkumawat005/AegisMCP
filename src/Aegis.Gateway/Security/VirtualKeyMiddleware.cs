using System.Text.Json;

namespace Aegis.Gateway.Security;

public sealed record VirtualKeyPolicy(
    string TenantId,
    string Team,
    int TpmLimit,
    int BurstCapacity,
    int MaxTokensCap,
    HashSet<string> AllowedModels);

public sealed class VirtualKeyMiddleware(RequestDelegate next, ILogger<VirtualKeyMiddleware> logger)
{
    private static readonly Dictionary<string, VirtualKeyPolicy> Policies = new(StringComparer.Ordinal)
    {
        ["vk-dev-demo-001"] = new(
            TenantId: "tenant-alpha",
            Team: "platform-engineering",
            TpmLimit: 60_000,
            BurstCapacity: 60_000,
            MaxTokensCap: 2_048,
            AllowedModels: new(StringComparer.OrdinalIgnoreCase) { "chat-fast", "reasoning-primary" }),
        ["vk-restricted-002"] = new(
            TenantId: "tenant-beta",
            Team: "support-bot",
            TpmLimit: 10_000,
            BurstCapacity: 10_000,
            MaxTokensCap: 512,
            AllowedModels: new(StringComparer.OrdinalIgnoreCase) { "chat-fast" }),
        ["vk-tight-budget-003"] = new(
            TenantId: "tenant-tight",
            Team: "qa-budget-test",
            TpmLimit: 300,
            BurstCapacity: 300,
            MaxTokensCap: 200,
            AllowedModels: new(StringComparer.OrdinalIgnoreCase) { "chat-fast" }),
        ["vk-bench-load-004"] = new(
            TenantId: "tenant-bench",
            Team: "sre-benchmarks",
            TpmLimit: 5_000_000,
            BurstCapacity: 5_000_000,
            MaxTokensCap: 2_048,
            AllowedModels: new(StringComparer.OrdinalIgnoreCase) { "chat-fast", "reasoning-primary" })
    };

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/v1/chat"))
        {
            await next(context);
            return;
        }

        var key = context.Request.Headers["X-Aegis-Virtual-Key"].ToString();
        if (string.IsNullOrWhiteSpace(key) || !Policies.TryGetValue(key, out var policy))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "invalid_virtual_key",
                message = "Provide a valid X-Aegis-Virtual-Key header."
            });
            return;
        }

        context.Request.EnableBuffering();
        string? requestedModel = null;
        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            if (doc.RootElement.TryGetProperty("model", out var modelEl) && modelEl.ValueKind == JsonValueKind.String)
            {
                requestedModel = modelEl.GetString();
            }
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "malformed_json" });
            return;
        }
        finally
        {
            context.Request.Body.Position = 0;
        }

        if (string.IsNullOrWhiteSpace(requestedModel) || !policy.AllowedModels.Contains(requestedModel))
        {
            logger.LogWarning("Tenant {TenantId} denied access to model {Model}", policy.TenantId, requestedModel ?? "none");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "model_not_allowed",
                tenant = policy.TenantId,
                requested_model = requestedModel,
                allowed_models = policy.AllowedModels
            });
            return;
        }

        context.Items["Aegis.VirtualKeyPolicy"] = policy;
        context.Request.Headers["X-Aegis-Tenant"] = policy.TenantId;
        context.Response.Headers["X-Aegis-Tenant"] = policy.TenantId;

        await next(context);
    }
}