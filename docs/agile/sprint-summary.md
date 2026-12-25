# Agile Delivery & Jira Execution Archive (`AEGIS`)

> **Why this archive exists:** Jira Cloud Free disables anonymous public browsing. This document mirrors our Jira Scrum board (`AegisMCP` / key `AEGIS`) and links every completed story directly to its merged GitHub Pull Request and verification evidence.

## Iterative Delivery Log (Jira Plan -> GitHub Shipped)
| Jira Key | Sprint | Summary | Status | Verification Evidence |
| :--- | :--- | :--- | :--- | :--- |
| **AEGIS-1** | Sprint 1 | Scaffold Aspire 17 gateway, Python MCP v2, and Mock SSE LLM | Done | PR #1 merged; 3 local `curl.exe` proxy checks passed |
| **AEGIS-2** | Sprint 1 | Enforce OAuth 2.1 JWT auth (Keycloak), MCP 2026-07-28 validation, and Virtual Keys | Done | PR #2 merged; 6 security checks (`401`/`403`/`-32022`/`-32601`) passed |
| **AEGIS-3** | Sprint 1 | Implement Redis Lua Reserve-and-Settle TPM limiter, TCP Vegas load shedder, and Polly failover | Done | PR #3 merged; live Toxiproxy 10s hang failover + negative token debt verified |
| **AEGIS-4** | Sprint 2 | Add PostgreSQL schema, SHA-256 idempotency guards, Wolverine outbox, NATS JetStream, and fail-closed HITL approvals | Done | PR #4 merged; `downstream_status: 200`, `422` tamper guard, `EXPIRED` timer, 5/5 JetStream receipts consumed in Python |
| **AEGIS-5** | Sprint 2 | Add OpenTelemetry GenAI tracing, SRE burn-rate `promtool` tests, Testcontainers chaos suite, and open-model k6 benchmarks | Done | PR #5 merged; CI green (`3/3` chaos tests, `4/4` `promtool` cases), GameDay Postmortem #001 published |
| **AEGIS-6** | Sprint 2 | Add live Control-Plane Dashboard, OpenTofu 1.12 `$0/mo` IaC, 6 MADR ADRs, `release-please` `v1.0.0`, and portfolio README | Done | PR #6 merged + `v1.0.0` GitHub Release & `CHANGELOG.md` |

## Defects Triaged & Resolved During Iterative Testing
1. **Protocol Edge Gap (`AEGIS-4`):** Missing `params._meta` envelope keys initially passed gateway validation and failed downstream at Python MCP SDK v2 (`-32602`). Hardened `McpProtocolMiddleware` to reject missing `_meta` at the edge and forwarded `Mcp-Method`/`Mcp-Name` on approved replays.
2. **Vegas Concurrency Collapse (`AEGIS-5`, GameDay #1):** Single-sample minimum RTT tracking caused `15.6 ms` Windows timer ticks to shrink concurrency down to `8`. Replaced with smoothed healthy window averages (`0.95/0.05` EWMA) and tightened Polly breaker window to `10s / 0.15`, lifting PoC 1B success from `88.51%` to `100.00%` and PoC 2 rescued failovers from `22` to `455`.