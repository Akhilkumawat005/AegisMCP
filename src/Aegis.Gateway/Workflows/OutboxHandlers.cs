using System.Text.Json;
using Aegis.Gateway.Data;
using Microsoft.EntityFrameworkCore;
using NATS.Client.JetStream;
using Wolverine;

namespace Aegis.Gateway.Workflows;

public sealed record ActionReceiptCreated(
    Guid ReceiptId,
    string TraceId,
    string Subject,
    string InvokedTool,
    string PolicyVerdict,
    int LatencyMs,
    int StatusCode,
    string? WorkflowInstanceId,
    DateTimeOffset CreatedAt);

public sealed record ApprovalDeadlineExpired(string WorkflowInstanceId);

public sealed class ActionReceiptOutboxHandler
{
    public static async Task HandleAsync(
        ActionReceiptCreated evt,
        INatsJSContext js,
        ILogger<ActionReceiptOutboxHandler> logger,
        CancellationToken ct)
    {
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(evt);
        var ack = await js.PublishAsync("aegis.audit.receipt", payloadBytes, cancellationToken: ct);
        ack.EnsureSuccess();

        logger.LogInformation(
            "Outbox -> NATS JetStream ack seq={Seq} for receipt={ReceiptId} tool={Tool} verdict={Verdict}",
            ack.Seq, evt.ReceiptId, evt.InvokedTool, evt.PolicyVerdict);
    }
}

public sealed class ApprovalTimeoutHandler
{
    public static async Task HandleAsync(
        ApprovalDeadlineExpired evt,
        AegisDbContext db,
        IMessageBus bus,
        ILogger<ApprovalTimeoutHandler> logger,
        CancellationToken ct)
    {
        // Atomic fail-closed transition: only expire if still PENDING
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE approval_requests
            SET status = 'EXPIRED',
                decided_by = 'system:fail-closed-timer',
                decided_at = NOW()
            WHERE workflow_instance_id = {evt.WorkflowInstanceId}
              AND status = 'PENDING'
            """, ct);

        if (updated == 0)
        {
            logger.LogInformation("Durable timer fired for {WorkflowId}, already decided.", evt.WorkflowInstanceId);
            return;
        }

        var approval = await db.ApprovalRequests
            .AsNoTracking()
            .FirstAsync(x => x.WorkflowInstanceId == evt.WorkflowInstanceId, ct);

        var expiredBody = JsonSerializer.Serialize(new
        {
            status = "EXPIRED",
            workflow_id = approval.WorkflowInstanceId,
            tool = approval.ToolName,
            message = "Approval deadline elapsed; fail-closed policy rejected execution."
        });

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE idempotency_records
            SET status = 'FAILED',
                http_status = 408,
                response_body = {expiredBody}::jsonb
            WHERE idempotency_key = {approval.IdempotencyKey}
            """, ct);

        var receipt = new ActionReceiptEntity
        {
            TraceId = $"timer-{approval.WorkflowInstanceId}",
            Subject = approval.Subject,
            InvokedTool = approval.ToolName,
            PolicyVerdict = "EXPIRED_FAIL_CLOSED",
            LatencyMs = 0,
            StatusCode = StatusCodes.Status408RequestTimeout,
            WorkflowInstanceId = approval.WorkflowInstanceId
        };
        db.ActionReceipts.Add(receipt);

        await bus.PublishAsync(new ActionReceiptCreated(
            receipt.ReceiptId, receipt.TraceId, receipt.Subject, receipt.InvokedTool,
            receipt.PolicyVerdict, receipt.LatencyMs, receipt.StatusCode,
            receipt.WorkflowInstanceId, receipt.CreatedAt));

        logger.LogWarning(
            "FAIL-CLOSED TIMEOUT: expired workflow {WorkflowId} for tool {Tool} (never auto-approved).",
            approval.WorkflowInstanceId, approval.ToolName);
    }
}