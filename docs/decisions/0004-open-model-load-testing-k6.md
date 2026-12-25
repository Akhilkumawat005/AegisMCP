# ADR-0004: Open-Model Arrival-Rate Load Testing & Little's Law VU Sizing

- **Status:** Accepted
- **Date:** 2026-12-25
- **Ticket:** AEGIS-5

## Context and Problem Statement
Closed-model load tests (`constant-vus`, default JMeter/Locust loops) pause virtual users whenever the server stalls, causing Coordinated Omission that severely understates tail latency.

## Considered Options
1. **Closed-model `constant-vus`** — Simple, but hides stalls by dropping arrival rate during slowdowns.
2. **Open-model `constant-arrival-rate` with `dropped_iterations: ['count==0']` gate** — Schedules arrivals independently of response time and sizes `preAllocatedVUs` / `maxVUs` via Little's Law (`L = lambda * W`).

## Decision Outcome
Chosen option: **Option 2 (Open-Model Grafana k6)**, paired with an explicit `PoC 1A` vs. `PoC 1B` benchmark proving the measurement gap.

## Consequences
- **Good:** Empirically exposed a **37.7× p99 understatement** during an identical 1.5 s Toxiproxy stall (`40.58 ms` closed vs. `1.53 s` open) and caught Vegas concurrency collapse during Run 1.
- **Bad:** Under-allocating `preAllocatedVUs` causes k6 to drop iterations while scaling up VUs (observed as 9 dropped iterations in PoC 1B when active VUs hit 55 against `preAllocatedVUs = 50`).

## Confirmation
Verified via `benchmarks/run-pocs.ps1` and committed JSON exports in `benchmarks/results/`.