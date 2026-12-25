using Microsoft.EntityFrameworkCore;

namespace Aegis.Gateway.Data;

public sealed class McpToolPolicyEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ServerName { get; set; } = "AegisTools";
    public string ToolName { get; set; } = "";
    public string PolicyMode { get; set; } = "read_only"; // read_only | approval_required | denied
    public int ApprovalTimeoutSec { get; set; } = 300;
}

public sealed class IdempotencyRecordEntity
{
    public string IdempotencyKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public string Status { get; set; } = "IN_PROGRESS"; // IN_PROGRESS | COMPLETED | FAILED
    public int HttpStatus { get; set; }
    public string ResponseBody { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ApprovalRequestEntity
{
    public string WorkflowInstanceId { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string RequestPayloadJson { get; set; } = "{}";
    public string Status { get; set; } = "PENDING"; // PENDING | APPROVED | REJECTED | EXPIRED
    public string? DecidedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset DeadlineAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? ExecutionResultJson { get; set; }
}

public sealed class ActionReceiptEntity
{
    public Guid ReceiptId { get; set; } = Guid.NewGuid();
    public string TraceId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string InvokedTool { get; set; } = "";
    public string PolicyVerdict { get; set; } = "";
    public int LatencyMs { get; set; }
    public int StatusCode { get; set; }
    public string? WorkflowInstanceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AegisDbContext(DbContextOptions<AegisDbContext> options) : DbContext(options)
{
    public DbSet<McpToolPolicyEntity> ToolPolicies => Set<McpToolPolicyEntity>();
    public DbSet<IdempotencyRecordEntity> IdempotencyRecords => Set<IdempotencyRecordEntity>();
    public DbSet<ApprovalRequestEntity> ApprovalRequests => Set<ApprovalRequestEntity>();
    public DbSet<ActionReceiptEntity> ActionReceipts => Set<ActionReceiptEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<McpToolPolicyEntity>(e =>
        {
            e.ToTable("mcp_tool_policies");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.ServerName).HasColumnName("server_name");
            e.Property(x => x.ToolName).HasColumnName("tool_name");
            e.Property(x => x.PolicyMode).HasColumnName("policy_mode");
            e.Property(x => x.ApprovalTimeoutSec).HasColumnName("approval_timeout_sec");
            e.HasIndex(x => new { x.ServerName, x.ToolName }).IsUnique();
        });

        modelBuilder.Entity<IdempotencyRecordEntity>(e =>
        {
            e.ToTable("idempotency_records");
            e.HasKey(x => x.IdempotencyKey);
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
            e.Property(x => x.Subject).HasColumnName("subject");
            e.Property(x => x.RequestHash).HasColumnName("request_hash");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.HttpStatus).HasColumnName("http_status");
            e.Property(x => x.ResponseBody).HasColumnName("response_body").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<ApprovalRequestEntity>(e =>
        {
            e.ToTable("approval_requests");
            e.HasKey(x => x.WorkflowInstanceId);
            e.Property(x => x.WorkflowInstanceId).HasColumnName("workflow_instance_id");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
            e.Property(x => x.Subject).HasColumnName("subject");
            e.Property(x => x.ToolName).HasColumnName("tool_name");
            e.Property(x => x.RequestPayloadJson).HasColumnName("request_payload_json").HasColumnType("jsonb");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.DecidedBy).HasColumnName("decided_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.DeadlineAt).HasColumnName("deadline_at");
            e.Property(x => x.DecidedAt).HasColumnName("decided_at");
            e.Property(x => x.ExecutionResultJson).HasColumnName("execution_result_json");
        });

        modelBuilder.Entity<ActionReceiptEntity>(e =>
        {
            e.ToTable("action_receipts");
            e.HasKey(x => x.ReceiptId);
            e.Property(x => x.ReceiptId).HasColumnName("receipt_id");
            e.Property(x => x.TraceId).HasColumnName("trace_id");
            e.Property(x => x.Subject).HasColumnName("subject");
            e.Property(x => x.InvokedTool).HasColumnName("invoked_tool");
            e.Property(x => x.PolicyVerdict).HasColumnName("policy_verdict");
            e.Property(x => x.LatencyMs).HasColumnName("latency_ms");
            e.Property(x => x.StatusCode).HasColumnName("status_code");
            e.Property(x => x.WorkflowInstanceId).HasColumnName("workflow_instance_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });
    }

    public static async Task InitializeSchemaAsync(AegisDbContext db, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS mcp_tool_policies (
                id UUID PRIMARY KEY,
                server_name TEXT NOT NULL,
                tool_name TEXT NOT NULL,
                policy_mode TEXT NOT NULL CHECK (policy_mode IN ('read_only', 'approval_required', 'denied')),
                approval_timeout_sec INT NOT NULL DEFAULT 300,
                UNIQUE (server_name, tool_name)
            );

            CREATE TABLE IF NOT EXISTS idempotency_records (
                idempotency_key TEXT PRIMARY KEY,
                subject TEXT NOT NULL,
                request_hash CHAR(64) NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('IN_PROGRESS', 'COMPLETED', 'FAILED')),
                http_status INT NOT NULL,
                response_body JSONB NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            CREATE TABLE IF NOT EXISTS approval_requests (
                workflow_instance_id TEXT PRIMARY KEY,
                idempotency_key TEXT NOT NULL UNIQUE,
                subject TEXT NOT NULL,
                tool_name TEXT NOT NULL,
                request_payload_json JSONB NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('PENDING', 'APPROVED', 'REJECTED', 'EXPIRED')),
                decided_by TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                deadline_at TIMESTAMPTZ NOT NULL,
                decided_at TIMESTAMPTZ NULL,
                execution_result_json TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS action_receipts (
                receipt_id UUID PRIMARY KEY,
                trace_id TEXT NOT NULL,
                subject TEXT NOT NULL,
                invoked_tool TEXT NOT NULL,
                policy_verdict TEXT NOT NULL,
                latency_ms INT NOT NULL,
                status_code INT NOT NULL,
                workflow_instance_id TEXT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );

            INSERT INTO mcp_tool_policies (id, server_name, tool_name, policy_mode, approval_timeout_sec)
            VALUES
                ('11111111-1111-1111-1111-111111111111', 'AegisTools', 'search_docs', 'read_only', 0),
                ('22222222-2222-2222-2222-222222222222', 'AegisTools', 'issue_refund', 'approval_required', 300),
                ('33333333-3333-3333-3333-333333333333', 'AegisTools', 'delete_record', 'denied', 0)
            ON CONFLICT (server_name, tool_name) DO NOTHING;
            """, ct);
    }
}