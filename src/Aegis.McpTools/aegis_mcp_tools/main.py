from collections import deque
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
import logging
import os
from typing import Any

from fastapi import FastAPI
from faststream.nats import JStream, NatsBroker
from mcp.server import MCPServer

logging.basicConfig(level=logging.INFO)
logger = logging.getLogger("aegis.mcp_tools")

mcp = MCPServer("AegisTools")
nats_url = (
    os.environ.get("NATS_URI")
    or os.environ.get("ConnectionStrings__nats")
    or "nats://127.0.0.1:4222"
)
broker = NatsBroker(nats_url)
audit_stream = JStream(name="AEGIS_AUDIT", subjects=["aegis.audit.>"])
recent_audit_events: deque[dict[str, Any]] = deque(maxlen=50)


@mcp.tool()
def search_docs(query: str) -> str:
    """Read-only tool: search internal resilience engineering runbooks."""
    return f"Runbook match for '{query}': enforce stream_ttft_timeout and Vegas concurrency limits."


@mcp.tool()
def issue_refund(order_id: str, amount_cents: int) -> str:
    """Mutating tool: executes a customer refund ONLY after HITL approval in AegisMCP."""
    logger.warning("EXECUTING MUTATING TOOL issue_refund: order=%s amount_cents=%s", order_id, amount_cents)
    return f"Refund processed: order={order_id}, amount_cents={amount_cents}."


@mcp.tool()
def delete_record(record_id: str) -> str:
    """Denied tool: blocked by AegisMCP gateway policy."""
    return f"Deleted {record_id}"


@broker.subscriber("aegis.audit.>", stream=audit_stream, durable="aegis-python-auditor")
async def on_action_receipt(event: dict[str, Any]) -> None:
    recent_audit_events.appendleft(event)
    logger.info(
        "NATS JetStream audit receipt consumed -> tool=%s verdict=%s status=%s receipt_id=%s",
        event.get("invokedTool") or event.get("InvokedTool"),
        event.get("policyVerdict") or event.get("PolicyVerdict"),
        event.get("statusCode") or event.get("StatusCode"),
        event.get("receiptId") or event.get("ReceiptId"),
    )


mcp_app = mcp.streamable_http_app(stateless_http=True)


@asynccontextmanager
async def lifespan(app: FastAPI) -> AsyncIterator[None]:
    async with mcp.session_manager.run():
        await broker.start()
        try:
            yield
        finally:
            if hasattr(broker, "stop"):
                await broker.stop()
            else:
                await broker.close()


app = FastAPI(title="Aegis MCP Tools & JetStream Auditor", lifespan=lifespan)


@app.get("/health")
def health() -> dict[str, str]:
    return {"status": "ok", "service": "aegis-mcp-tools"}


@app.get("/audit/recent")
def audit_recent() -> dict[str, Any]:
    return {"count": len(recent_audit_events), "events": list(recent_audit_events)}


# Mount last so /health and /audit/recent match first while /mcp serves Streamable HTTP
app.mount("/", mcp_app)