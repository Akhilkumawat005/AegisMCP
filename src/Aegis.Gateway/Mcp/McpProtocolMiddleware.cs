using System.Text.Json;

namespace Aegis.Gateway.Mcp;

public sealed class McpProtocolMiddleware(RequestDelegate next, ILogger<McpProtocolMiddleware> logger)
{
    public const string SupportedVersion = "2026-07-28";

    private static readonly HashSet<string> TrustedOrigins = new(StringComparer.OrdinalIgnoreCase)
    {
        "http://127.0.0.1:5000",
        "http://localhost:5000",
        "http://localhost:5173"
    };

    private static readonly HashSet<string> RemovedStatefulMethods = new(StringComparer.Ordinal)
    {
        "initialize",
        "notifications/initialized",
        "ping",
        "logging/setLevel",
        "notifications/roots/list_changed"
    };

    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "issue_refund",
        "delete_record"
    };

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        // 1. Stateless MCP 2026-07-28 accepts POST only (no GET SSE stream)
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST";
            await context.Response.WriteAsJsonAsync(new { error = "method_not_allowed", allow = "POST" });
            return;
        }

        // 2. Reject untrusted browser Origin headers (prevents DNS rebinding / CSRF)
        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !TrustedOrigins.Contains(origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "untrusted_origin", origin });
            return;
        }

        // 3. Strip removed legacy session headers
        context.Request.Headers.Remove("Mcp-Session-Id");
        context.Request.Headers.Remove("Last-Event-ID");

        // 4. Buffer and parse JSON-RPC 2.0 body
        context.Request.EnableBuffering();
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null, -32700, "Parse error");
            return;
        }
        finally
        {
            context.Request.Body.Position = 0;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null, -32600, "Invalid Request");
                return;
            }

            object? requestId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Null
                ? JsonSerializer.Deserialize<object>(idEl.GetRawText())
                : null;

            var method = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String
                ? methodEl.GetString() ?? ""
                : "";

            string? metaVersion = null;
            string? toolName = null;
            if (root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
            {
                if (paramsEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    toolName = nameEl.GetString();
                }

                if (paramsEl.TryGetProperty("_meta", out var metaEl) &&
                    metaEl.ValueKind == JsonValueKind.Object &&
                    metaEl.TryGetProperty("io.modelcontextprotocol/protocolVersion", out var verEl) &&
                    verEl.ValueKind == JsonValueKind.String)
                {
                    metaVersion = verEl.GetString();
                }
            }

            // 5. Enforce MCP-Protocol-Version and Mcp-Method header consistency (-32020)
            var headerVersion = context.Request.Headers["MCP-Protocol-Version"].ToString();
            var headerMethod = context.Request.Headers["Mcp-Method"].ToString();

            if (string.IsNullOrEmpty(headerVersion))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32020,
                    "HeaderMismatch: MCP-Protocol-Version header is required.");
                return;
            }

            if (!string.IsNullOrEmpty(metaVersion) && !string.Equals(headerVersion, metaVersion, StringComparison.Ordinal))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32020,
                    "HeaderMismatch: MCP-Protocol-Version header does not match params._meta protocolVersion.");
                return;
            }

            if (!string.IsNullOrEmpty(headerMethod) && !string.Equals(headerMethod, method, StringComparison.Ordinal))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32020,
                    "HeaderMismatch: Mcp-Method header does not match JSON-RPC method.");
                return;
            }

            // 6. Enforce supported protocol version (-32022 UnsupportedProtocolVersion)
            if (!string.Equals(headerVersion, SupportedVersion, StringComparison.Ordinal))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32022,
                    "Unsupported protocol version",
                    new { supported = new[] { SupportedVersion }, requested = headerVersion });
                return;
            }

            // 7. Reject removed legacy stateful methods (-32601)
            if (RemovedStatefulMethods.Contains(method))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status404NotFound, requestId, -32601,
                    $"Method '{method}' was removed in stateless MCP {SupportedVersion}. Use 'server/discover' instead.");
                return;
            }

            // 8. Serve mandatory server/discover directly at the gateway with cache hints
            if (string.Equals(method, "server/discover", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.Headers["MCP-Protocol-Version"] = SupportedVersion;
                await context.Response.WriteAsJsonAsync(new
                {
                    jsonrpc = "2.0",
                    id = requestId,
                    result = new
                    {
                        resultType = "complete",
                        supportedVersions = new[] { SupportedVersion },
                        capabilities = new { tools = new { } },
                        instructions = "AegisMCP gateway: read-only tools require mcp:read; mutating tools require mcp:write and approval.",
                        ttlMs = 3_600_000,
                        cacheScope = "public",
                        _meta = new Dictionary<string, object>
                        {
                            ["io.modelcontextprotocol/serverInfo"] = new { name = "AegisMCP", version = "0.2.0" }
                        }
                    }
                });
                return;
            }

            // 9. Enforce OAuth 2.1 tool-level scopes (mcp:read vs mcp:write)
            var scopes = context.User.FindAll("scope")
                .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .ToHashSet(StringComparer.Ordinal);

            var requiredScope = (string.Equals(method, "tools/call", StringComparison.Ordinal) &&
                                 toolName is not null &&
                                 WriteTools.Contains(toolName))
                ? "mcp:write"
                : "mcp:read";

            if (!scopes.Contains(requiredScope))
            {
                logger.LogWarning("Forbidden MCP call {Method}/{Tool}: missing scope {Scope}", method, toolName ?? "n/a", requiredScope);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.Headers.WWWAuthenticate = $"Bearer error=\"insufficient_scope\", scope=\"{requiredScope}\"";
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "insufficient_scope",
                    required_scope = requiredScope,
                    tool = toolName
                });
                return;
            }

            // 10. Anti-token-passthrough: strip caller's raw OAuth Bearer token before proxying downstream
            var subject = context.User.FindFirst("azp")?.Value
                          ?? context.User.FindFirst("sub")?.Value
                          ?? "unknown";

            context.Request.Headers.Remove("Authorization");
            context.Request.Headers["X-Aegis-Subject"] = subject;
            context.Request.Headers["X-Aegis-Scopes"] = string.Join(' ', scopes);

            logger.LogInformation(
                "Authorized MCP {Version} {Method} ({Tool}) for subject={Subject}",
                headerVersion, method, toolName ?? "n/a", subject);
        }

        await next(context);
    }

    private static Task WriteJsonRpcErrorAsync(
        HttpContext context,
        int httpStatus,
        object? id,
        int code,
        string message,
        object? data = null)
    {
        context.Response.StatusCode = httpStatus;
        object payload = data is null
            ? new { jsonrpc = "2.0", id, error = new { code, message } }
            : new { jsonrpc = "2.0", id, error = new { code, message, data } };
        return context.Response.WriteAsJsonAsync(payload);
    }
}