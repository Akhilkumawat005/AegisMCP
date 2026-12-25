# AegisMCP — Resilient AI Agent & MCP Governance Gateway

[![CI: Build, Chaos Tests & SRE Alerts](https://github.com/Akhilkumawat005/AegisMCP/actions/workflows/ci.yml/badge.svg)](https://github.com/Akhilkumawat005/AegisMCP/actions/workflows/ci.yml)

**AegisMCP** is a cloud-native, polyglot distributed control plane built with **.NET 10 LTS (YARP, Polly v8, WolverineFx v6)** and **Python 3.14 (FastAPI, Official MCP SDK v2, FastStream)** orchestrated by **Aspire 17**. It sits between AI agents and downstream LLMs or **Model Context Protocol (MCP `2026-07-28`)** tool servers to enforce OAuth 2.1 security, atomic token budgets, priority-tiered adaptive load shedding, circuit-broken failover, fail-closed human approvals, and OpenTelemetry observability.

> **Quick Links:** [Architecture](#architecture-overview) | [Tech Stack](#technology-stack--2026-design-choices) | [Core Features](#deep-dive-core-distributed-systems-capabilities) | [Benchmarks](#verified-poc-benchmarks--gameday-results) | [API Reference](#api--endpoint-reference) | [Quick Start](#quick-start--reproducing-all-tests) | [Jira & Agile](#agile-execution-jira--github-traceability) | [ADRs](docs/decisions/) | [Postmortem](docs/postmortems/001-hung-stream-failover-gameday.md) | **Demo Video:** `[Add 2-Min Loom Link]`

---

## Table of Contents
1. [Why This Project Exists (Problem Statement)](#1-why-this-project-exists-problem-statement)
2. [Architecture Overview](#architecture-overview)
3. [Technology Stack & 2026 Design Choices](#technology-stack--2026-design-choices)
4. [Deep Dive: Core Distributed-Systems Capabilities](#deep-dive-core-distributed-systems-capabilities)
5. [PostgreSQL Data Model](#postgresql-data-model)
6. [Verified PoC Benchmarks & GameDay Results](#verified-poc-benchmarks--gameday-results)
7. [API & Endpoint Reference](#api--endpoint-reference)
8. [Repository Structure](#repository-structure)
9. [Quick Start & Reproducing All Tests](#quick-start--reproducing-all-tests)
10. [Agile Execution: Jira & GitHub Traceability](#agile-execution-jira--github-traceability)
11. [Cloud Deployment ($0/Month OpenTofu 1.12 Architecture)](#cloud-deployment-0month-opentofu-112-architecture)
12. [Where This Breaks & Known Limitations](#where-this-breaks--known-limitations)

---

## 1. Why This Project Exists (Problem Statement)

When teams move AI agents from prototypes into production, basic HTTP proxies and chatbot wrappers break down under real distributed-systems failures:
- **Hung LLM Streams:** A stalled SSE response holds open sockets and worker threads until callers time out, cascading across the service fleet.
- **Token Budget Leaks:** Request-per-minute (RPM) limits treat 50-token and 30,000-token prompts identically, while in-memory counters silently multiply quotas across replicas.
- **Runaway Agent Loops:** Misbehaving background agents flood shared endpoints and starve interactive user traffic.
- **Unsafe Autonomous Side Effects & Duplicate Retries:** Without policy gates outside LLM prompts and idempotency keys, retries can trigger duplicate financial mutations (e.g., double refunds).
- **Misleading Benchmarks (Coordinated Omission):** Default closed-loop load testers pause sending requests during server stalls, hiding real p99 tail latency.

**AegisMCP** solves all five problems in one reproducible, chaos-tested reference architecture.

---

## Architecture Overview

```text
                          AI Agents / Clients / Dashboard UI
                                         |
            OAuth 2.1 JWT (aud/iss/CIMD) | X-Aegis-Virtual-Key + X-Aegis-Priority
                                         v
+---------------------------------------------------------------------------------------+
|  Aegis.Gateway (.NET 10 LTS + YARP + Embedded Control-Plane UI at http://127.0.0.1:5000)
|                                                                                       |
|  [Edge Security]      Keycloak OAuth 2.1 PRM + RFC 8707 aud + RFC 9207 iss            |
|                       Stateless MCP 2026-07-28 Guard + Anti-Token-Passthrough         |
|  [Traffic Control]    Atomic Redis Lua Reserve-and-Settle TPM Limiter (token debt)    |
|                       TCP Vegas Priority-Tiered Adaptive Concurrency (Tier-0/1/2)     |
|  [LLM Failover]       Ordered Polly v8 Pipeline:                                      |
|                       10s Total Timeout -> Jittered Retry -> Circuit Breaker -> 2s TTFT
|  [Correctness/Audit]  PostgreSQL Policy Gate (read_only / approval_required / denied) |
|                       SHA-256 Idempotency-Key Guard (422 mismatch / 409 conflict)     |
|                       WolverineFx v6 Transactional Outbox + Fail-Closed Durable Timer |
+-------------+----------------------------+------------------------------+-------------+
              |                            |                              |
   Via Shopify Toxiproxy (:8666)    NATS JetStream (AEGIS_AUDIT)     OTLP (gRPC/HTTP)
              |                            |                              |
              v                            v                              v
+---------------------------+  +---------------------------+  +-------------------------+
| Aegis.MockUpstreams (.NET)|  | Aegis.McpTools (Python)   |  | Observability Stack     |
| - Primary LLM (:5101)     |  | - Python 3.14 (Astral uv) |  | - Aspire 17 Dashboard   |
| - Backup LLM  (:5102)     |  | - Official MCP SDK v2     |  | - OTel Collector        |
| - Streaming SSE ($0 cost) |  | - FastStream Consumer     |  |   (memory_limiter ->    |
+---------------------------+  |   (/audit/recent)         |  |    spanmetrics ->       |
                               +---------------------------+  |    tail_sampling)       |
                                                              | - Prometheus promtool   |
                                                              |   SRE Burn-Rate Alerts  |
                                                              +-------------------------+
```

### Screenshots
> *(Add your screenshots to `docs/images/` after verifying the dashboard and Jira board!)*
> - Control-Plane Dashboard (`http://127.0.0.1:5000/`): `docs/images/dashboard.png`
> - Aspire 17 Live Traces & Metrics: `docs/images/aspire-traces.png`
> - Jira Scrum Board (`AEGIS-1` to `AEGIS-7` Done): `docs/images/jira-board.png`

---

## Technology Stack & 2026 Design Choices

| Layer | Technology & Version | Why It Was Chosen (See ADRs) |
| :--- | :--- | :--- |
| **Edge Proxy Runtime** | C# / **.NET 10 LTS** + **YARP** (`Yarp.ReverseProxy`) | Supported through Nov 2028; high-throughput Kestrel proxy minimizes per-hop agent latency (`ADR-0001`). |
| **MCP Tool & Audit Plane** | **Python 3.14** (`uv`) + **MCP SDK v2** (`mcp>=2.2`) + **FastAPI** + **FastStream** | Native AI/MCP ecosystem using stateless `MCPServer` + typed NATS JetStream consumers (`ADR-0001`, `ADR-0005`). |
| **Local Orchestration** | **Aspire 17.0** (plain `.NET` AppHost, `AddDotnetProject`, `AddPythonApp`) | Single-command `aspire run` boots Postgres, Redis, NATS, Keycloak, Toxiproxy, .NET, and Python with live OTel UI. |
| **Resilience Pipeline** | **`Microsoft.Extensions.Http.Resilience` 10.11.0** (Polly v8) | Deterministic pipeline ordering + built-in telemetry; transitive usage is exempt from Polly's Nov 2026 OSMF (`ADR-0002`). |
| **Outbox & Durable Timers** | **WolverineFx v6** (`6.67.1`, MIT) + **EF Core PostgreSQL 10** | Fully open-source MIT alternative to commercial MassTransit v9; atomic EF Core outbox + crash-safe timers (`ADR-0002`). |
| **Identity & Auth** | **Keycloak 26.8.3** (`--features=cimd,resource-indicators`) | Authentic OAuth 2.1 Resource Server testing with RFC 8707 `aud`, RFC 9207 `iss`, and CIMD (`ADR-0005`). |
| **Rate Limit & Messaging** | **Redis** (Atomic Lua) + **NATS JetStream** (CNCF Graduated Nov 2026) | Zero multi-replica TPM drift (`ADR-0003`); lightweight single-binary durable streaming across C# and Python. |
| **Chaos & Load Testing** | **Shopify Toxiproxy 2.12**, **Testcontainers.Toxiproxy 4.17**, **Grafana k6 v2.4** | Reproducible TCP fault injection in CI + open-model `constant-arrival-rate` load tests (`ADR-0004`). |
| **Observability & SRE** | **OpenTelemetry 1.22** (`gen_ai.*`), **OTel Collector**, **Prometheus `promtool`** | Vendor-neutral telemetry, tail sampling (95% healthy drop, 100% errors kept), and CI-tested SRE burn alerts (`ADR-0006`). |
| **Cloud IaC & Releases** | **OpenTofu 1.12**, **Docker**, **GitHub Actions**, **Google `release-please` v4** | Open-governance `$0/month` serverless IaC + automated SemVer `CHANGELOG.md` and GitHub Releases. |

---

## Deep Dive: Core Distributed-Systems Capabilities

### 1. Stateless MCP `2026-07-28` Protocol & OAuth 2.1 Security Boundary
- **Protected Resource Metadata:** Serves `GET /.well-known/oauth-protected-resource/mcp` advertising the gateway resource identifier, authorization server, and scopes (`mcp:read`, `mcp:write`).
- **Strict Token Validation:** Rejects missing/invalid tokens with `401 Unauthorized` + `WWW-Authenticate: Bearer resource_metadata="..."`, enforces exact `aud` (RFC 8707) and `iss` (RFC 9207), and enforces tool-level scopes (`403 insufficient_scope` if a `mcp:read` client calls `issue_refund`).
- **Anti-Token-Passthrough:** Strips the caller's raw `Authorization` header after verification and forwards scoped internal headers (`X-Aegis-Subject`, `X-Aegis-Scopes`) so downstream servers never handle raw user bearer tokens.
- **Stateless `2026-07-28` Contract:** POST-only (`405 Allow: POST`), `Origin` allowlisting (`403`), mandatory `server/discover` with `ttlMs`/`cacheScope`, strict `params._meta` and header validation (`-32020`, `-32022`, `-32602`), and explicit rejection of removed legacy methods like `initialize` (`404` / `-32601`).
- **Virtual Keys on `/v1/chat/completions`:** Maps `X-Aegis-Virtual-Key` credentials to tenant TPM limits, `max_tokens` caps, and allowed model lists (`401`/`403` enforcement).

### 2. Atomic Redis Lua Reserve-and-Settle TPM Limiter
- **Reserve Phase (Pre-Call):** Atomically refills the tenant's bucket using Redis `TIME` clamped monotonically (`math.max(0, now_ms - last_ms)`) so NTP jumps cannot grant free tokens, then deducts worst-case tokens (`estimated_prompt_tokens + max_tokens`). Returns `HTTP 429` + `Retry-After` if insufficient.
- **Settle Phase (Post-Call):** Reconciles actual LLM usage (`prompt_tokens + completion_tokens`) by refunding unused reserved tokens (`level + reserved - actual`). If actual usage exceeds the reservation, the balance intentionally drops negative (**token debt**), throttling subsequent requests proportionally.

### 3. Priority-Tiered TCP Vegas Adaptive Concurrency Limiter
- Prevents congestive collapse (Little's Law: `L = lambda * W`) before CPU saturates by estimating live queue depth `Q = L * (1 - RTT_baseline / RTT_current)` per upstream pool using smoothed healthy window averages (`0.95 / 0.05` EWMA).
- Partitions admission across `X-Aegis-Priority` headers: **`Tier-0`** (up to 100% of `L`), **`Tier-1`** (shed at 80%), and **`Tier-2`** (shed at 50% with jittered `429 Retry-After`).

### 4. Ordered Polly v8 Resilience Pipeline & Non-Silent Failover
- Executes outermost-to-innermost on `llm-primary`: **`10s Total Timeout` -> `Bounded Jittered Retry (1x)` -> `Circuit Breaker (10s window, 0.15 failure ratio, min 5 calls, 20s break)` -> `2s First-Token (TTFT) Timeout`**.
- Converts hung streams into fast failovers to `llm-backup` and stamps every response with `X-Aegis-Provider-Used` and `X-Aegis-Fallback-Triggered: true|false` so outages never hide silently.

### 5. PostgreSQL Policy Gate, SHA-256 Idempotency & Fail-Closed HITL Approvals
- **Policy Outside Prompts:** `search_docs` (`read_only`), `issue_refund` (`approval_required`), `delete_record` (`denied` -> `403`).
- **Idempotency Fingerprinting:** Mutating tools require `Idempotency-Key`. Stores `SHA256(method|path|subject|tool|canonical_args)`: exact retries return cached responses (`X-Aegis-Idempotent-Replay: true`), modified payloads return **`422 Unprocessable Entity`**, and concurrent races return **`409 Conflict`**.
- **Fail-Closed Durable Timers & Outbox:** Pending approvals persist in PostgreSQL alongside an immutable `action_receipts` row, a Wolverine outbox message (`ActionReceiptCreated`), and a PostgreSQL-backed durable deadline timer (`ApprovalDeadlineExpired`) in **one ACID transaction**. If the human does not decide before the deadline, the timer atomically marks the workflow **`EXPIRED`**—never auto-approving—and publishes an `EXPIRED_FAIL_CLOSED` receipt to **NATS JetStream**, consumed live by Python **FastStream**.

### 6. OpenTelemetry `gen_ai.*` Observability & Google SRE Burn-Rate Alerts
- Emits `CLIENT` spans (`chat {model}`) tagged with `gen_ai.operation.name`, `gen_ai.provider.name`, `gen_ai.request.model`, `gen_ai.prompt.version`, and token counts, plus Prometheus metrics (`aegis_requests_total`, `aegis_fallback_success_total`, `aegis_llm_ttft_seconds`, `aegis_load_shed_total`, `aegis_tokens_total`).
- `observability/otel-collector-config.yaml` enforces `memory_limiter` first, computes exact RED metrics via `spanmetrics` *before* dropping spans, and tail-samples 100% of errors, slow calls (`>500 ms`), fallbacks, and policy denials alongside 5% of healthy traffic.
- `observability/slo-alerts.yml` implements Google SRE multi-window burn-rate alerts (`14.4x` 1h/5m page, `6x` 6h/30m page, `1x` 3d/6h ticket on a 99.9% 30-day SLO with zero `for:` delay), verified via `promtool test rules` in CI.

---

## PostgreSQL Data Model

| Table | Primary Key | Key Columns & Purpose |
| :--- | :--- | :--- |
| `mcp_tool_policies` | `id (UUID)` | `server_name`, `tool_name`, `policy_mode` (`read_only` / `approval_required` / `denied`), `approval_timeout_sec` |
| `idempotency_records` | `idempotency_key` | `subject`, `request_hash (CHAR 64)`, `status`, `http_status`, `response_body (JSONB)` |
| `approval_requests` | `workflow_instance_id` | `idempotency_key (UNIQUE)`, `tool_name`, `request_payload_json (JSONB)`, `status` (`PENDING`/`APPROVED`/`REJECTED`/`EXPIRED`), `deadline_at`, `decided_by` |
| `action_receipts` | `receipt_id (UUID)` | `trace_id`, `subject`, `invoked_tool`, `policy_verdict`, `latency_ms`, `status_code`, `workflow_instance_id`, `created_at` |
| `wolverine.*` | Managed by WolverineFx | Durable outbox/inbox envelopes and scheduled timer state committed in the same PostgreSQL ACID transaction |

---

## Verified PoC Benchmarks & GameDay Results

All benchmarks ran locally against live Redis, PostgreSQL, NATS JetStream, and **Shopify Toxiproxy v2.12.0** using **Grafana k6 v2.4.0** (`benchmarks/run-pocs.ps1`). Raw JSON summaries are committed in [`benchmarks/results/`](benchmarks/results/).

GameDay #1 caught two real tuning defects on Run 1—single-sample OS timer jitter collapsing Vegas concurrency down to `8`, and a `30s / 0.5` circuit-breaker window opening too slowly. Fixing both (smoothed EWMA baseline + `10s / 0.15` breaker) produced the Before vs. After improvements below (full RCA in [`docs/postmortems/001-hung-stream-failover-gameday.md`](docs/postmortems/001-hung-stream-failover-gameday.md)):

| PoC Benchmark | Workload & Injected Fault | Run 1 (Before Tuning) | Run 2 (After Tuning) | Key Proof |
| :--- | :--- | :--- | :--- | :--- |
| **PoC 1A** (Closed `constant-vus`) | 5 VUs + `1,500 ms` Toxiproxy stall | p99 `37.43 ms` / max `1.53 s` | p99 **`40.58 ms`** / max `1.53 s` | Hides 97% of the stall (Coordinated Omission) |
| **PoC 1B** (Open `constant-arrival-rate`) | 40 RPS + identical `1,500 ms` stall | `88.51%` OK / p99 `1.53 s` | **`100.00%` OK (`791/791`)** / p99 **`1.53 s`** | Exposes **37.7x** true tail latency gap |
| **PoC 2** (Hung-Stream Failover) | 25 RPS + `6,000 ms` hang on `llm-primary` | `22` rescued / `35.62%` failed | **`455` rescued** / `4.31%` failed / `dropped = 0` | Fast 2 s TTFT + circuit-broken failover to `llm-backup` |
| **PoC 3** (Priority Load Shedding) | 15 RPS `Tier-0` + 120 RPS slow `Tier-2` burst | `Tier-0` 100% / p99 `41.67 ms` / `1,375` 429s | **`Tier-0` 100% (`301/301`)** / p99 **`40.88 ms`** / **`1,186`** 429s | `Tier-0` survives 8x runaway agent burst (`dropped = 0`) |
| **PoC 4** (HITL Durability & Outbox) | `issue_refund` retries, tamper, 8 s timeout | — | **`0`** dupes, **`422`** tamper, **`EXPIRED`** timer (`409`), **`5/5`** JetStream receipts in Python | End-to-end distributed correctness across C# & Python |
| **GitHub Actions CI** | Automated PR Gate (`.github/workflows/ci.yml`) | — | **`3/3`** `Testcontainers.Toxiproxy` chaos tests PASS (52s); **`4/4`** `promtool` SRE tests PASS (12s) | Continuous chaos & SLO alert verification |

---

## API & Endpoint Reference

| Method & Path | Service | Auth Required | Purpose |
| :--- | :--- | :--- | :--- |
| `GET /` | `Aegis.Gateway (:5000)` | Public | Embedded live Control-Plane Dashboard (circuit state, Vegas gauge, LLM playground, HITL queue, receipts) |
| `GET /health` | `Aegis.Gateway (:5000)` | Public | Liveness/readiness health probe |
| `GET /metrics/summary` | `Aegis.Gateway (:5000)` | Public | JSON snapshot of circuit states, Vegas limits, fallbacks, TPM rejects, and priority load-shed counts |
| `GET /.well-known/oauth-protected-resource/mcp` | `Aegis.Gateway (:5000)` | Public | OAuth 2.1 Protected Resource Metadata (RFC 9728 / MCP `2026-07-28`) |
| `POST /mcp` | `Aegis.Gateway (:5000)` | OAuth 2.1 Bearer JWT | Stateless MCP `2026-07-28` endpoint (`server/discover`, `tools/call` with policy & idempotency guards) |
| `POST /v1/chat/completions` | `Aegis.Gateway (:5000)` | `X-Aegis-Virtual-Key` | OpenAI-compatible JSON & SSE proxy with Redis Reserve-and-Settle TPM & circuit-broken failover |
| `GET /v1/approvals` | `Aegis.Gateway (:5000)` | Local Demo UI | Lists pending, approved, rejected, and fail-closed expired HITL workflows |
| `POST /v1/approvals/{workflowId}/decision` | `Aegis.Gateway (:5000)` | Local Demo UI | Human `APPROVE` or `REJECT` decision; triggers downstream Python tool execution on approve |
| `GET /v1/receipts` | `Aegis.Gateway (:5000)` | Local Demo UI | Lists immutable PostgreSQL Action Receipts |
| `GET /audit/recent` | `Aegis.McpTools (:8001)` | Local Internal | Returns `ActionReceiptCreated` events consumed live from NATS JetStream by Python FastStream |

---

## Repository Structure

```text
AegisMCP/
├── .github/workflows/
│   ├── ci.yml                     # .NET 10 build, Testcontainers.Toxiproxy chaos suite, promtool SRE rules
│   ├── pr-lint.yml                # Conventional Commits + [AEGIS-X] Jira key check (skips release bot)
│   └── release-please.yml         # Automated SemVer Release PR & CHANGELOG.md generation
├── src/
│   ├── Aegis.AppHost/             # Aspire 17.0 polyglot orchestrator (Postgres, Redis, NATS, Keycloak, Toxiproxy)
│   ├── Aegis.Gateway/             # .NET 10 YARP gateway, OAuth 2.1, Redis Lua TPM, Vegas, Polly, Wolverine, UI
│   ├── Aegis.McpTools/            # Python 3.14 (uv), Official MCP SDK v2, FastAPI, FastStream JetStream consumer
│   └── Aegis.MockUpstreams/       # Deterministic $0 Mock LLM Primary (:5101) & Backup (:5102) SSE server
├── tests/Aegis.ChaosTests/        # xUnit + live Docker Testcontainers.Toxiproxy chaos & Vegas unit tests
├── benchmarks/
│   ├── k6/                        # Open-model & closed-model k6 scripts (PoC 1A, 1B, 2, 3)
│   ├── results/                   # Committed raw JSON outputs from verified local runs
│   └── run-pocs.ps1               # End-to-end automated Toxiproxy + k6 benchmark runner
├── observability/
│   ├── otel-collector-config.yaml # memory_limiter -> spanmetrics -> tail_sampling OTel pipeline
│   ├── slo-alerts.yml             # Google SRE 14.4x / 6x / 1x multi-window burn-rate Prometheus rules
│   └── slo-alerts-test.yml        # Deterministic promtool unit test suite (4 outage/recovery scenarios)
├── infra/
│   ├── keycloak/aegis-realm.json  # Auto-imported OAuth 2.1 realm with 3 test clients (full, readonly, wrong-aud)
│   ├── toxiproxy/proxies.json     # Auto-configured llm-primary TCP proxy (:8666 -> :5101)
│   └── opentofu/                  # OpenTofu 1.12 $0/month serverless deployment module (Cloud Run + Neon/Upstash)
└── docs/
    ├── decisions/                 # 6 MADR 4.0 Architecture Decision Records (ADR-0001 to ADR-0006)
    ├── postmortems/               # Blameless GameDay Postmortem #001
    └── agile/sprint-summary.md    # Public Jira Scrum archive mapping AEGIS-1..AEGIS-7 to merged PRs
```

---

## Quick Start & Reproducing All Tests

### Prerequisites
- **.NET 10 SDK** (`dotnet --version` -> `10.0.x`)
- **Aspire 17 CLI** (`aspire --version` -> `17.0.x`)
- **Astral `uv`** (`uv --version`, auto-manages Python 3.14)
- **Docker Desktop** (running)
- **Grafana k6 v2.x** (optional, required only to re-run load benchmarks)

### 1. Boot the Full Polyglot Stack (One Command)
```powershell
aspire run --project src/Aegis.AppHost/Aegis.AppHost.csproj
```
Open the **Aspire Dashboard** link printed in your terminal to watch all 7 resources boot (`postgres`, `redis`, `nats`, `keycloak`, `toxiproxy`, `mock-upstreams`, `mcp-tools`, `aegis-gateway`), then open the live Control-Plane Dashboard at **`http://127.0.0.1:5000/`**.

### 2. Run Automated Chaos Tests & SRE Burn-Rate Verification
```powershell
# Runs Vegas unit tests + live Docker Testcontainers.Toxiproxy circuit-breaker test
dotnet test

# Runs all 4 Prometheus Google SRE multi-window burn-rate unit test cases
docker run --rm -v "${PWD}/observability:/w:ro" -w /w --entrypoint promtool prom/prometheus:v3.16.0 test rules slo-alerts-test.yml
```

### 3. Run the Reproducible Open-Model k6 Benchmark Suite
With `aspire run` active in Terminal 1, execute in Terminal 2:
```powershell
.\benchmarks\run-pocs.ps1
```

### 4. Quick Manual Smoke Tests (OAuth 2.1, HITL Approval & Outbox -> JetStream)
```powershell
# Mint a real OAuth 2.1 token from local Keycloak (aud=http://127.0.0.1:5000/mcp, scopes=mcp:read mcp:write)
$TOKEN = (curl.exe -s -X POST "http://127.0.0.1:8080/realms/aegis/protocol/openid-connect/token" `
  -d "grant_type=client_credentials&client_id=aegis-agent-client&client_secret=aegis-dev-secret" | ConvertFrom-Json).access_token

# Trigger a mutating MCP tool -> pauses with 202 Accepted (never auto-executes)
'{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"issue_refund","arguments":{"order_id":"ORD-101","amount_cents":5000},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}' |
  curl.exe -i -X POST http://127.0.0.1:5000/mcp `
    -H "Content-Type: application/json" `
    -H "Authorization: Bearer $TOKEN" `
    -H "MCP-Protocol-Version: 2026-07-28" `
    -H "Mcp-Method: tools/call" `
    -H "Mcp-Name: issue_refund" `
    -H "Idempotency-Key: demo-refund-001" `
    --data-binary "@-"
```
Then open **`http://127.0.0.1:5000/`**, click **Approve** in the HITL Queue, and inspect **`http://127.0.0.1:8001/audit/recent`** to see the Action Receipt consumed by Python FastStream over NATS JetStream.

---

## Agile Execution: Jira & GitHub Traceability

This project follows the **"Jira Knows What You Planned; GitHub Knows What Shipped"** workflow across iterative Scrum sprints:
- Every feature and bug fix is tracked in Jira Cloud (Space: **`AegisMCP`**, Key: **`AEGIS`**) from `AEGIS-1` through `AEGIS-7`.
- Every human Pull Request is gated by `.github/workflows/pr-lint.yml`, which enforces Conventional Commits plus an `[AEGIS-X]` ticket key (automatically skipping bot-generated Release PRs).
- Because Jira Cloud Free restricts anonymous public access, the complete sprint log, PR mapping, and triaged chaos defects are archived publicly in [`docs/agile/sprint-summary.md`](docs/agile/sprint-summary.md).
- Production versions and `CHANGELOG.md` are automated via **Google `release-please` v4**.

---

## Cloud Deployment ($0/Month OpenTofu 1.12 Architecture)

`infra/opentofu/main.tf` codifies a permanent free-tier serverless deployment designed to avoid surprise cloud bills (no NAT Gateways, no idle public IPv4 addresses, no paid EKS/RDS clusters):

| Component | Cloud Provider & Free Tier | Permanent Monthly Allowance |
| :--- | :--- | :--- |
| **Gateway & MCP Containers** | **Google Cloud Run** (`min_instance_count = 0`) | 180,000 vCPU-s, 360,000 GiB-s, 2M requests/mo |
| **PostgreSQL (Outbox/State)** | **Neon Free** | 100 CU-hrs/mo, 1 GB storage, 10 branches, scale-to-zero |
| **Redis (TPM Limiter)** | **Upstash Redis Free** (demo only; use local Redis for k6 load tests) | 250 MB RAM, 500K commands/mo |
| **Event Bus** | **Synadia Cloud Personal (NATS JetStream)** | 10 GiB transfer, 5 GiB JetStream storage |
| **Observability (LGTM)** | **Grafana Cloud Always Free** | 10K active metric series, 50 GB logs/traces/profiles |

Validate the IaC locally anytime with `tofu -chdir=infra/opentofu init -backend=false && tofu -chdir=infra/opentofu validate`.

---

## Where This Breaks & Known Limitations

- **Little's Law VU Headroom in PoC 1B:** During the 1.5 s Toxiproxy stall at 40 RPS, active VUs peaked at `55` against `preAllocatedVUs = 50`, producing `9` transient `dropped_iterations` while k6 dynamically allocated 5 extra VUs; configuring `preAllocatedVUs >= 70` eliminates this warm-up drop.
- **Scale-to-Zero Cold Starts:** Running Google Cloud Run (`min_instance_count = 0`) and Neon Free (5-minute auto-suspend) keeps hosting at `$0/month` at the cost of ~0.5–2 s cold-start latency on the first idle request.
- **Multi-Pod OTel Tail Sampling:** `observability/otel-collector-config.yaml` targets a single stateful Collector; horizontally scaling tail sampling across multiple Kubernetes pods requires a front-tier `loadbalancingexporter` routing spans by `TraceID` hash.
- **Upstash Free Command Ceiling:** High-RPS saturation benchmarks quickly exceed Upstash's 500K monthly command cap and must run against local Docker or self-hosted Redis.
- **Development-Stage `gen_ai.*` Conventions:** OpenTelemetry's `gen_ai.*` semantic conventions remain at Development stability and may rename attributes; all SLO burn-rate alerts intentionally anchor on stable HTTP status attributes instead.