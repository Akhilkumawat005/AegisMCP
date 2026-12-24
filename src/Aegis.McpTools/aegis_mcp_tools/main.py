from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from fastapi import FastAPI
from mcp.server import MCPServer

mcp = MCPServer("AegisTools")


@mcp.tool()
def search_docs(query: str) -> str:
    """Read-only tool: search internal resilience engineering runbooks."""
    return f"Runbook match for '{query}': enforce stream_ttft_timeout and Vegas concurrency limits."


@mcp.tool()
def issue_refund(order_id: str, amount_cents: int) -> str:
    """Mutating tool: executes a refund (will be HITL-gated by AegisMCP in Milestone 4)."""
    return f"Refund processed: order={order_id}, amount_cents={amount_cents}."


mcp_app = mcp.streamable_http_app(stateless_http=True)


@asynccontextmanager
async def lifespan(app: FastAPI) -> AsyncIterator[None]:
    async with mcp.session_manager.run():
        yield


app = FastAPI(title="Aegis MCP Tools", lifespan=lifespan)


@app.get("/health")
def health() -> dict[str, str]:
    return {"status": "ok", "service": "aegis-mcp-tools"}


app.mount("/", mcp_app)