# ADR-0003: Distributed Reserve-and-Settle TPM Rate Limiting in Redis Lua

- **Status:** Accepted
- **Date:** 2026-12-25
- **Ticket:** AEGIS-3

## Context and Problem Statement
Request-per-minute (RPM) limiters allow huge prompts to drain provider quotas while staying under RPM caps. In-memory token buckets silently multiply limits by gateway replica count, and wall-clock math is vulnerable to NTP clock jumps.

## Considered Options
1. **Standard RPM rate limiter** — Treats 50-token and 30,000-token prompts identically.
2. **In-memory per-replica token bucket** — 3 replicas silently grant 3× tenant budget.
3. **Atomic Redis Lua Reserve-and-Settle with monotonic elapsed-time floor** — Reserves worst-case (`prompt + max_tokens`) pre-call and settles actual usage post-call (refunding unused tokens or applying negative token debt).

## Decision Outcome
Chosen option: **Option 3 (Atomic Redis Lua Reserve-and-Settle)** with hard gateway-enforced `max_tokens` caps per virtual key.

## Consequences
- **Good:** Eliminates multi-replica quota multiplication and prevents single oversized calls from blowing past tenant budgets.
- **Bad:** Adds two small Redis RTTs (Reserve + Settle) per `/v1/chat/completions` call and requires local/self-hosted Redis during saturation load tests (Upstash Free caps at 500K commands/month).

## Confirmation
Verified live in Milestone 3 Test 2 (`vk-tight-budget-003`): over-budget completion drove `X-Aegis-Tpm-Remaining` negative and triggered `HTTP 429` with `Retry-After` on the next call.