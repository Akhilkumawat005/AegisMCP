using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aegis.Gateway.Data;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace Aegis.Gateway.Workflows;

public sealed record ApprovalDecisionRequest(string Decision, string? Reviewer);

public static class ApprovalEndpoints
{
    public static void MapApprovalAndReceiptEndpoints(this WebApplication app)
    {
        app.MapGet("/v1/approvals", async (AegisDbContext db, CancellationToken ct) =>
        {
            var items = await db.ApprovalRequests
                .AsNoTracking()
                .OrderByDescending(x => x.CreatedAt)
                .Take(25)
                .Select(x => new
                {
                    x.WorkflowInstanceId,
                    x.IdempotencyKey,
                    x.Subject,
                    x.ToolName,
                    x.Status,
                    x.DecidedBy,
                    x.CreatedAt,
                    x.DeadlineAt,
                    x.DecidedAt
                })
                .ToListAsync(ct);

            return Results.Ok(new { count = items.Count, approvals = items });
        });

        app.MapGet("/v1/receipts", async (AegisDbContext db, CancellationToken ct) =>
        {
            var items = await db.ActionReceipts
                .AsNoTracking()
                .OrderByDescending(x => x.CreatedAt)
                .Take(25)
                .ToListAsync(ct);

            return Results.Ok(new { count = items.Count, receipts = items });
        });

        app.MapPost("/v1/approvals/{workflowId}/decision", async (
            string workflowId,
            ApprovalDecisionRequest req,
            IDbContextOutbox<AegisDbContext> outbox,
            IHttpClientFactory httpClientFactory,
            CancellationToken ct) =>
        {
            var decision = req.Decision?.Trim().ToUpperInvariant();
            if (decision is not ("APPROVE" or "REJECT"))
            {
                return Results.BadRequest(new { error = "invalid_decision", allowed = new[] { "APPROVE", "REJECT" } });
            }

            var reviewer = string.IsNullOrWhiteSpace(req.Reviewer) ? "reviewer@aegis.local" : req.Reviewer.Trim();
            var targetStatus = decision == "APPROVE" ? "APPROVED" : "REJECTED";

            var claimed = await outbox.DbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE approval_requests
                SET status = {targetStatus},
                    decided_by = {reviewer},
                    decided_at = NOW()
                WHERE workflow_instance_id = {workflowId}
                  AND status = 'PENDING'
                  AND deadline_at > NOW()
                """, ct);

            if (claimed == 0)
            {
                var current = await outbox.DbContext.ApprovalRequests
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.WorkflowInstanceId == workflowId, ct);

                if (current is null)
                {
                    return Results.NotFound(new { error = "workflow_not_found", workflow_id = workflowId });
                }

                return Results.Conflict(new
                {
                    error = "workflow_not_pending",
                    workflow_id = workflowId,
                    current_status = current.Status,
                    deadline_at = current.DeadlineAt,
                    message = "Workflow already decided or deadline already passed (fail-closed)."
                });
            }

            var approval = await outbox.DbContext.ApprovalRequests
                .FirstAsync(x => x.WorkflowInstanceId == workflowId, ct);

            if (decision == "REJECT")
            {
                var rejectedBody = JsonSerializer.Serialize(new
                {
                    status = "REJECTED",
                    workflow_id = workflowId,
                    tool = approval.ToolName,
                    decided_by = reviewer
                });

                await outbox.DbContext.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE idempotency_records
                    SET status = 'FAILED', http_status = 403, response_body = {rejectedBody}::jsonb
                    WHERE idempotency_key = {approval.IdempotencyKey}
                    """, ct);

                var rejReceipt = new ActionReceiptEntity
                {
                    TraceId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"),
                    Subject = approval.Subject,
                    InvokedTool = approval.ToolName,
                    PolicyVerdict = "REJECTED_BY_HUMAN",
                    LatencyMs = 0,
                    StatusCode = StatusCodes.Status403Forbidden,
                    WorkflowInstanceId = workflowId
                };
                outbox.DbContext.ActionReceipts.Add(rejReceipt);

                await outbox.PublishAsync(new ActionReceiptCreated(
                    rejReceipt.ReceiptId, rejReceipt.TraceId, rejReceipt.Subject, rejReceipt.InvokedTool,
                    rejReceipt.PolicyVerdict, rejReceipt.LatencyMs, rejReceipt.StatusCode,
                    rejReceipt.WorkflowInstanceId, rejReceipt.CreatedAt));

                await outbox.SaveChangesAndFlushMessagesAsync(ct);
                return Results.Ok(new { status = "REJECTED", workflow_id = workflowId, decided_by = reviewer });
            }

            var sw = Stopwatch.StartNew();
            var client = httpClientFactory.CreateClient("mcp-tools-direct");
            using var mcpReq = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent(approval.RequestPayloadJson, Encoding.UTF8, "application/json")
            };
            mcpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            mcpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            mcpReq.Headers.Add("MCP-Protocol-Version", "2026-07-28");
            mcpReq.Headers.Add("Mcp-Method", "tools/call");
            mcpReq.Headers.Add("Mcp-Name", approval.ToolName);
            mcpReq.Headers.Add("X-Aegis-Approved-Workflow", workflowId);

            using var mcpResp = await client.SendAsync(mcpReq, ct);
            var toolOutput = await mcpResp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            approval.ExecutionResultJson = toolOutput;

            var succeeded = mcpResp.IsSuccessStatusCode;
            var verdict = succeeded ? "APPROVED_EXECUTED" : "APPROVED_EXECUTION_FAILED";
            var idemStatus = succeeded ? "COMPLETED" : "FAILED";
            var idemHttpStatus = succeeded ? StatusCodes.Status200OK : (int)mcpResp.StatusCode;

            var completedObj = new
            {
                status = verdict,
                workflow_id = workflowId,
                tool = approval.ToolName,
                decided_by = reviewer,
                downstream_status = (int)mcpResp.StatusCode,
                tool_response = toolOutput
            };
            var completedBody = JsonSerializer.Serialize(completedObj);

            await outbox.DbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE idempotency_records
                SET status = {idemStatus},
                    http_status = {idemHttpStatus},
                    response_body = {completedBody}::jsonb
                WHERE idempotency_key = {approval.IdempotencyKey}
                """, ct);

            var execReceipt = new ActionReceiptEntity
            {
                TraceId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N"),
                Subject = approval.Subject,
                InvokedTool = approval.ToolName,
                PolicyVerdict = verdict,
                LatencyMs = (int)sw.ElapsedMilliseconds,
                StatusCode = (int)mcpResp.StatusCode,
                WorkflowInstanceId = workflowId
            };
            outbox.DbContext.ActionReceipts.Add(execReceipt);

            await outbox.PublishAsync(new ActionReceiptCreated(
                execReceipt.ReceiptId, execReceipt.TraceId, execReceipt.Subject, execReceipt.InvokedTool,
                execReceipt.PolicyVerdict, execReceipt.LatencyMs, execReceipt.StatusCode,
                execReceipt.WorkflowInstanceId, execReceipt.CreatedAt));

            await outbox.SaveChangesAndFlushMessagesAsync(ct);

            return Results.Json(completedObj, statusCode: idemHttpStatus);
        });
    }
}