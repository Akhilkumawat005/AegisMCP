# ADR-0001: Polyglot Gateway Runtime (.NET 10 + YARP Edge & Python 3.14 MCP Tool Plane)

- **Status:** Accepted
- **Date:** 2026-12-25
- **Ticket:** AEGIS-1

## Context and Problem Statement
Agent workflows chain multiple LLM and MCP tool invocations per user turn, so proxy latency compounds across every hop. We need an edge proxy with low tail latency alongside a tool plane aligned with the Python AI ecosystem.

## Considered Options
1. **Pure Python (FastAPI / Litestar on Uvicorn/Granian)** — Single language, but lower raw proxy throughput and higher per-worker memory overhead on hot HTTP paths.
2. **Pure C# / .NET 10** — Highest throughput, but omits Python MCP SDK v2 and FastStream ecosystem fluency.
3. **Polyglot via Aspire 17 (.NET 10 + YARP Gateway + Python 3.14 MCP v2 & FastStream Tools)** — Combines compiled Kestrel/YARP proxy performance with native Python MCP tool authoring under one `aspire run` command.

## Decision Outcome
Chosen option: **Option 3 (Polyglot via Aspire 17)**, placing .NET 10 + YARP on the latency-sensitive proxy path and Python 3.14 (`uv`) on the MCP tool and JetStream audit plane.

## Consequences
- **Good:** Sub-50 ms `Tier-0` p99 (`40.88 ms`) under a 120 RPS burst while retaining full Python MCP SDK v2 interoperability.
- **Bad:** Requires maintaining two runtime toolchains (`net10.0` and `uv` Python 3.14) and separate container images.

## Confirmation
Verified end-to-end via Aspire 17 orchestration and `benchmarks/results/poc3-priority-shed.json` (`Tier-0 p99 = 40.88 ms`).