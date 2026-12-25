# GameDay Postmortem #001: Hung-Stream Failover, Coordinated Omission & Vegas Tuning

- **Date:** 2026-12-25
- **Owner:** Akhilesh Kumawat
- **Severity:** Controlled GameDay (PoC 1–3 Chaos & Open-Model Load Suite)
- **Linked Jira Ticket:** AEGIS-5

## 1. Executive Summary
During GameDay #1, we injected controlled network stalls into `llm-primary` via Shopify Toxiproxy (`v2.12.0`) and hammered AegisMCP with Grafana k6 (`v2.4.0`). The first run surfaced two real distributed-systems tuning bugs: (1) a single-sample minimum baseline in our TCP Vegas limiter caused OS timer jitter on Windows to collapse the concurrency window, and (2) an overly wide 30 s circuit-breaker sampling window delayed failover. Fixing both raised PoC 1B success from `88.51%` to **`100.00%`** and PoC 2 rescued failovers from `22` to **`455`**.

## 2. Measured Before vs. After Results (`benchmarks/results/*.json`)
| Benchmark | Metric | Run 1 (Before Fix) | Run 2 (After Fix) |
| :--- | :--- | :--- | :--- |
| **PoC 1A** (`constant-vus`, 5 VUs, 1.5 s stall) | p99 / max | 37.43 ms / 1.53 s | 40.58 ms / 1.53 s |
| **PoC 1B** (`constant-arrival-rate`, 40 RPS, 1.5 s stall) | Success / p99 / dropped | 88.51% / 1.53 s / 0 | **100.00%** / **1.53 s** / 9 |
| **PoC 2** (25 RPS, 6 s hung stream on `llm-primary`) | Rescued / Failure rate / dropped | 22 / 35.62% / 0 | **455** / 4.31% / **0** |
| **PoC 3** (`Tier-0` 15 RPS + `Tier-2` 120 RPS burst) | `Tier-0` OK / `Tier-0` p99 / `Tier-2` 429s | 301/301 / 41.67 ms / 1,375 | **301/301** / **40.88 ms** / **1,186** |

### Key Observation: Coordinated Omission Gap
Under the identical 1.5 s Toxiproxy stall, closed-loop `constant-vus` reported **`p(99) = 40.58 ms`** while open-model `constant-arrival-rate` reported **`p(99) = 1.53 s`** — a **37.7× understatement** of real user tail latency.

## 3. Root Cause vs. Contributing Factors
- **Root Cause 1 (Run 1 Concurrency Collapse):** Updating `_baselineRttMs` from single-sample minimums allowed rare `15.6 ms` OS timer ticks to skew the baseline against `~31 ms` healthy averages, tricking Vegas into shrinking `limit` down to `8`.
- **Root Cause 2 (Slow Circuit Opening):** `SamplingDuration = 30s` and `FailureRatio = 0.5` buffered too many pre-fault healthy calls before opening the breaker during sudden hangs.
- **Contributing Factor (PoC 1B `dropped_iterations = 9`):** `preAllocatedVUs: 50` was 5 VUs below the `55` active VUs required by Little's Law during the 1.5 s stall, causing 9 dropped iterations while k6 scaled `vus_max` to `59`.

## 4. Preventive Action Items
| Action Item | Type | Owner | Status |
| :--- | :--- | :--- | :--- |
| Smooth Vegas baseline RTT over healthy window averages (`0.95/0.05` EWMA) | Prevent | Akhilesh | Done (`AEGIS-5`) |
| Tighten Polly v8 circuit breaker (`10s` window, `0.15` ratio, `20s` break) | Mitigate | Akhilesh | Done (`AEGIS-5`) |
| Gate every PR on `Testcontainers.Toxiproxy` + `promtool test rules` in CI | Prevent | Akhilesh | Done (`AEGIS-5`) |
| Size PoC 1B `preAllocatedVUs` >= `70` (above Little's Law stall peak) on next run | Prevent | Akhilesh | Tracked |