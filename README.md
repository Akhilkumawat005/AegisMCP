# AegisMCP — Resilient AI Agent & MCP Governance Gateway

A cloud-native, polyglot control plane (**.NET 10 + YARP** edge gateway & **Python 3.14 MCP SDK v2** tool plane orchestrated by **Aspire 17**) that protects production AI workflows against runaway agent loops, hung LLM streams, duplicate mutating side effects, and unsafe autonomous tool execution.

> **Walkthrough Video:** `[Add 2-Minute Loom Link Here]` | **Release:** `v1.0.0` | **Architecture Records:** [`docs/decisions/`](docs/decisions/) | **GameDay Postmortem:** [`docs/postmortems/001-hung-stream-failover-gameday.md`](docs/postmortems/001-hung-stream-failover-gameday.md)

---

## Architecture at a Glance

```text
AI Agent / Client
   |  OAuth 2.1 JWT (aud/iss/CIMD) or X-Aegis-Virtual-Key
   v
+-------------------------------------------------------------------------+
| Aegis.Gateway (.NET 10 LTS + YARP + Embedded Control-Plane UI at /)     |
|  1. Stateless MCP 2026-07-28 Guard (server/discover, -32020/-32022)     |
|  2. Anti-Token-Passthrough (strips raw Bearer token before proxying)    |
|  3. Atomic Redis Lua Reserve-and-Settle TPM Limiter (negative debt)     |
|  4. Priority-Tiered TCP Vegas Adaptive Concurrency & Load Shedder       |
|  5. Ordered Polly v8 Pipeline (10s Total -> Retry -> Breaker -> 2s TTFT)|
|  6. PostgreSQL Policy Gate + SHA-256 Idempotency + Wolverine Outbox     |
+-------+--------------------------+---------------------------+----------+
        | (via Toxiproxy :8666)    | (NATS JetStream)          | (OTLP)
        v                          v                           v
 Mock LLM Primary (:5101)   Aegis.McpTools (Python 3.14)  OTel Collector
 Mock LLM Backup  (:5102)   MCP SDK v2 + FastStream       -> Grafana Cloud
                                                          -> SRE Burn Alerts
```

---

## Verified Proof-of-Concept Benchmark Results

All benchmarks were executed locally against live Redis, PostgreSQL, NATS JetStream, and **Shopify Toxiproxy v2.12.0** using **Grafana k6 v2.4.0**. Raw JSON exports are committed in [`benchmarks/results/`](benchmarks/results/).

| PoC Benchmark | Workload & Injected Fault | Measured Result (After Tuning) | What It Proves |
| :--- | :--- | :--- | :--- |
| **PoC 1A vs. 1B** (Coordinated Omission Audit) | Identical `1,500 ms` Toxiproxy stall; Closed `constant-vus` (5 VUs) vs. Open `constant-arrival-rate` (40 RPS) | Closed p99: **`40.58 ms`** vs. Open p99: **`1.53 s`** (`100.00%` success, `791/791`) | Closed-loop tests understated true user tail latency by **37.7x** |
| **PoC 2** (Hung-Stream Failover) | 25 RPS open model + `6,000 ms` stall on `llm-primary` for 10 s | **`455`** calls rescued by `llm-backup` (`95.68%` overall OK, `dropped_iterations = 0`) | 2 s First-Token timeout + Polly v8 circuit breaker shifts load rapidly without silent failover |
| **PoC 3** (Priority Load Shedding) | 15 RPS `Tier-0` interactive + sudden 120 RPS slow `Tier-2` agent burst | **`100.00%` `Tier-0` availability (`301/301`)**, `Tier-0` p99 = **`40.88 ms`**, **`1,186`** `Tier-2` calls shed (`429`), `dropped = 0` | Protects interactive users from congestive collapse during runaway agent loops |
| **PoC 4** (Durability & Outbox) | Mutating `issue_refund` retries, payload tampering, 8 s timeout, NATS JetStream | **`0`** duplicate executions, **`422`** on tampered SHA-256 payload, **`EXPIRED`** fail-closed timer (`409`), **`5/5`** receipts consumed in Python | Strict distributed correctness and crash-safe auditability across C# & Python |
| **CI Automation** | GitHub Actions (`ci.yml`) on every Pull Request | **`3/3`** `.NET 10` + live `Testcontainers.Toxiproxy` chaos tests PASS; **`4/4`** Prometheus `promtool` SRE burn-rate scenarios PASS | Automated regression safety on chaos resilience and 99.9% 30-day SLO alerting (`14.4x / 6x / 1x`) |

---

## Quick Start (One Command Locally)

**Prerequisites:** `.NET 10 SDK`, `Aspire 17 CLI`, `Astral uv`, and running `Docker Desktop`.

```powershell
# 1. Boot Postgres, Redis, NATS JetStream, Keycloak 26.8, Toxiproxy, Python MCP v2, Mock LLM & Gateway
aspire run --project src/Aegis.AppHost/Aegis.AppHost.csproj

# 2. Open the live Control-Plane Dashboard
start http://127.0.0.1:5000

# 3. Run unit + live Docker Testcontainers/Toxiproxy chaos tests
dotnet test

# 4. Run reproducible open-model k6 benchmarks (requires Grafana k6)
.\benchmarks\run-pocs.ps1
```

---

## Engineering Artifacts & Agile Rigor
- **6 MADR 4.0 ADRs:** [`docs/decisions/`](docs/decisions/) (runtime selection, licensing, Redis Lua TPM, open-model k6, MCP 2026-07-28/OAuth 2.1, OTel tail sampling)
- **Blameless GameDay Postmortem:** [`docs/postmortems/001-hung-stream-failover-gameday.md`](docs/postmortems/001-hung-stream-failover-gameday.md) (documents real Before/After fixes for Vegas baseline collapse and breaker tuning)
- **Public Jira Scrum Archive (`AEGIS-1`–`AEGIS-6`):** [`docs/agile/sprint-summary.md`](docs/agile/sprint-summary.md)
- **Observability & SRE Alerts:** [`observability/otel-collector-config.yaml`](observability/otel-collector-config.yaml) & [`observability/slo-alerts.yml`](observability/slo-alerts.yml)
- **`$0/month` Serverless Cloud IaC:** [`infra/opentofu/main.tf`](infra/opentofu/main.tf) (OpenTofu 1.12 -> Google Cloud Run scale-to-zero + Neon + Upstash + Synadia)

---

## Where This Breaks & Known Limitations
- **Little's Law VU Headroom in PoC 1B:** During the 1.5 s Toxiproxy stall, active VUs peaked at `55` against `preAllocatedVUs = 50`, resulting in `9` dropped iterations while k6 scaled up to `59` VUs; sizing `preAllocatedVUs >= 70` eliminates this transient warm-up drop.
- **Scale-to-Zero Cold Starts on Free Cloud Tiers:** Deploying to Google Cloud Run (`min_instance_count = 0`) and Neon Free (5-minute auto-suspend) keeps hosting at `$0/month` but introduces sub-second to ~2 s cold-start wake latency on the first idle request.
- **Single-Instance vs. Multi-Pod OTel Tail Sampling:** `observability/otel-collector-config.yaml` runs a single stateful Collector; horizontally scaling tail sampling in multi-pod Kubernetes requires adding a front-tier `loadbalancingexporter` hashed by `TraceID`.
- **Upstash Free Command Ceiling:** Upstash Free allows 500K commands/month, so high-RPS saturation benchmarks must run against local Docker or self-hosted Redis rather than Upstash.
- **Development-Stage `gen_ai.*` Semantic Conventions:** OTel `gen_ai.*` attributes remain at Development stability and may undergo future renames; all production SLO burn-rate alerts are anchored on stable HTTP status attributes instead.