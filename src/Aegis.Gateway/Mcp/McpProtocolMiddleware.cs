using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Gateway.Data;
using Aegis.Gateway.Workflows;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;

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

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "POST";
            await context.Response.WriteAsJsonAsync(new { error = "method_not_allowed", allow = "POST" });
            return;
        }

        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !TrustedOrigins.Contains(origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "untrusted_origin", origin });
            return;
        }

        context.Request.Headers.Remove("Mcp-Session-Id");
        context.Request.Headers.Remove("Last-Event-ID");

        context.Request.EnableBuffering();
        string rawBody;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true))
        {
            rawBody = await reader.ReadToEndAsync(context.RequestAborted);
        }
        context.Request.Body.Position = 0;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            await WriteJsonRpcErrorAsync(context, StatusCodes.Status400BadRequest, null, -32700, "Parse error");
            return;
        }

        string method;
        string? toolName = null;
        string canonicalArgs = "{}";
        string subject;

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

            method = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String
                ? methodEl.GetString() ?? ""
                : "";

            string? metaVersion = null;
            var hasClientCapabilities = false;

            if (root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
            {
                if (paramsEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    toolName = nameEl.GetString();
                }

                if (paramsEl.TryGetProperty("arguments", out var argsEl))
                {
                    canonicalArgs = argsEl.GetRawText();
                }

                if (paramsEl.TryGetProperty("_meta", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
                {
                    if (metaEl.TryGetProperty("io.modelcontextprotocol/protocolVersion", out var verEl) &&
                        verEl.ValueKind == JsonValueKind.String)
                    {
                        metaVersion = verEl.GetString();
                    }

                    if (metaEl.TryGetProperty("io.modelcontextprotocol/clientCapabilities", out var capsEl) &&
                        capsEl.ValueKind == JsonValueKind.Object)
                    {
                        hasClientCapabilities = true;
                    }
                }
            }

            var headerVersion = context.Request.Headers["MCP-Protocol-Version"].ToString();
            var headerMethod = context.Request.Headers["Mcp-Method"].ToString();

            if (string.IsNullOrEmpty(headerVersion))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32020,
                    "HeaderMismatch: MCP-Protocol-Version header is required.");
                return;
            }

            if (!string.Equals(headerVersion, SupportedVersion, StringComparison.Ordinal))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32022,
                    "Unsupported protocol version",
                    new { supported = new[] { SupportedVersion }, requested = headerVersion });
                return;
            }

            if (RemovedStatefulMethods.Contains(method))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status404NotFound, requestId, -32601,
                    $"Method '{method}' was removed in stateless MCP {SupportedVersion}. Use 'server/discover' instead.");
                return;
            }

            // Enforce MCP 2026-07-28 mandatory per-request _meta envelope at the gateway edge
            if (string.IsNullOrEmpty(metaVersion) || !hasClientCapabilities)
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32602,
                    "params._meta must be an object carrying 'io.modelcontextprotocol/protocolVersion' and 'io.modelcontextprotocol/clientCapabilities'.");
                return;
            }

            if (!string.Equals(headerVersion, metaVersion, StringComparison.Ordinal) ||
                (!string.IsNullOrEmpty(headerMethod) && !string.Equals(headerMethod, method, StringComparison.Ordinal)))
            {
                await WriteJsonRpcErrorAsync(
                    context, StatusCodes.Status400BadRequest, requestId, -32020,
                    "HeaderMismatch: MCP-Protocol-Version and Mcp-Method headers must match request params.");
                return;
            }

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
                        instructions = "AegisMCP governance gateway: mutating tools require Idempotency-Key and HITL approval.",
                        ttlMs = 3_600_000,
                        cacheScope = "public",
                        _meta = new Dictionary<string, object>
                        {
                            ["io.modelcontextprotocol/serverInfo"] = new { name = "AegisMCP", version = "0.4.0" }
                        }
                    }
                });
                return;
            }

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

            subject = context.User.FindFirst("azp")?.Value
                      ?? context.User.FindFirst("sub")?.Value
                      ?? "unknown";

            context.Request.Headers.Remove("Authorization");
            context.Request.Headers["X-Aegis-Subject"] = subject;
            context.Request.Headers["X-Aegis-Scopes"] = string.Join(' ', scopes);
        }

        if (!string.Equals(method, "tools/call", StringComparison.Ordinal) || string.IsNullOrEmpty(toolName))
        {
            await next(context);
            return;
        }

        var outbox = context.RequestServices.GetRequiredService<IDbContextOutbox<AegisDbContext>>();
        var traceId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
        var ct = context.RequestAborted;

        var policy = await outbox.DbContext.ToolPolicies
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.ToolName == toolName, ct);

        var policyMode = policy?.PolicyMode ?? "approval_required";

        if (string.Equals(policyMode, "denied", StringComparison.Ordinal))
        {
            await PersistReceiptAndPublishAsync(outbox, traceId, subject, toolName, "DENIED", 0, 403, null, ct);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "policy_denied",
                tool = toolName,
                message = $"Tool '{toolName}' is explicitly blocked by AegisMCP gateway policy."
            }, ct);
            return;
        }

        if (string.Equals(policyMode, "approval_required", StringComparison.Ordinal))
        {
            var idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString().Trim();
            if (string.IsNullOrEmpty(idempotencyKey))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "missing_idempotency_key",
                    tool = toolName,
                    message = "Mutating tools require an Idempotency-Key header."
                }, ct);
                return;
            }

            var requestHash = ComputeSha256($"POST|/mcp|{subject}|{toolName}|{canonicalArgs}");

            var existing = await outbox.DbContext.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, ct);

            if (existing is not null)
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("Idempotency mismatch for key={Key} tool={Tool}", idempotencyKey, toolName);
                    context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        error = "idempotency_payload_mismatch",
                        idempotency_key = idempotencyKey,
                        message = "This Idempotency-Key was previously used with different arguments."
                    }, ct);
                    return;
                }

                context.Response.StatusCode = existing.HttpStatus;
                context.Response.Headers["X-Aegis-Idempotent-Replay"] = "true";
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(existing.ResponseBody, ct);
                return;
            }

            var timeoutSec = policy?.ApprovalTimeoutSec ?? 300;
            if (int.TryParse(context.Request.Headers["X-Aegis-Approval-Timeout-Sec"], out var overrideSec))
            {
                timeoutSec = Math.Clamp(overrideSec, 5, 3600);
            }

            var workflowId = $"wf-{SanitizeSlug(subject)}-{SanitizeSlug(idempotencyKey)}";
            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSec);

            var acceptedPayload = JsonSerializer.Serialize(new
            {
                status = "PENDING_APPROVAL",
                workflow_id = workflowId,
                idempotency_key = idempotencyKey,
                tool = toolName,
                deadline_at = deadline,
                decision_endpoint = $"/v1/approvals/{workflowId}/decision",
                message = "Execution paused pending human sign-off. Workflow fails closed on timeout."
            });

            outbox.DbContext.IdempotencyRecords.Add(new IdempotencyRecordEntity
            {
                IdempotencyKey = idempotencyKey,
                Subject = subject,
                RequestHash = requestHash,
                Status = "IN_PROGRESS",
                HttpStatus = StatusCodes.Status202Accepted,
                ResponseBody = acceptedPayload
            });

            outbox.DbContext.ApprovalRequests.Add(new ApprovalRequestEntity
            {
                WorkflowInstanceId = workflowId,
                IdempotencyKey = idempotencyKey,
                Subject = subject,
                ToolName = toolName,
                RequestPayloadJson = rawBody,
                Status = "PENDING",
                DeadlineAt = deadline
            });

            var receipt = new ActionReceiptEntity
            {
                TraceId = traceId,
                Subject = subject,
                InvokedTool = toolName,
                PolicyVerdict = "APPROVAL_REQUIRED",
                LatencyMs = 0,
                StatusCode = StatusCodes.Status202Accepted,
                WorkflowInstanceId = workflowId
            };
            outbox.DbContext.ActionReceipts.Add(receipt);

            await outbox.PublishAsync(new ActionReceiptCreated(
                receipt.ReceiptId, receipt.TraceId, receipt.Subject, receipt.InvokedTool,
                receipt.PolicyVerdict, receipt.LatencyMs, receipt.StatusCode,
                receipt.WorkflowInstanceId, receipt.CreatedAt));

            await outbox.ScheduleAsync(new ApprovalDeadlineExpired(workflowId), TimeSpan.FromSeconds(timeoutSec));

            try
            {
                await outbox.SaveChangesAndFlushMessagesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "idempotency_conflict",
                    idempotency_key = idempotencyKey,
                    message = "Concurrent request already in progress for this Idempotency-Key."
                }, ct);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status202Accepted;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(acceptedPayload, ct);
            return;
        }

        var sw = Stopwatch.StartNew();
        await next(context);
        sw.Stop();

        await PersistReceiptAndPublishAsync(
            outbox, traceId, subject, toolName, "ALLOWED",
            (int)sw.ElapsedMilliseconds, context.Response.StatusCode, null, CancellationToken.None);
    }

    private static async Task PersistReceiptAndPublishAsync(
        IDbContextOutbox<AegisDbContext> outbox,
        string traceId,
        string subject,
        string toolName,
        string verdict,
        int latencyMs,
        int statusCode,
        string? workflowId,
        CancellationToken ct)
    {
        var receipt = new ActionReceiptEntity
        {
            TraceId = traceId,
            Subject = subject,
            InvokedTool = toolName,
            PolicyVerdict = verdict,
            LatencyMs = latencyMs,
            StatusCode = statusCode,
            WorkflowInstanceId = workflowId
        };
        outbox.DbContext.ActionReceipts.Add(receipt);

        await outbox.PublishAsync(new ActionReceiptCreated(
            receipt.ReceiptId, receipt.TraceId, receipt.Subject, receipt.InvokedTool,
            receipt.PolicyVerdict, receipt.LatencyMs, receipt.StatusCode,
            receipt.WorkflowInstanceId, receipt.CreatedAt));

        await outbox.SaveChangesAndFlushMessagesAsync(ct);
    }

    private static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }

    private static string SanitizeSlug(string input)
    {
        var chars = input.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-').ToArray();
        return new string(chars);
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