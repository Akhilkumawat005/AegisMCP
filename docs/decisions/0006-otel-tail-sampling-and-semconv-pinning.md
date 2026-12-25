# ADR-0006: OpenTelemetry GenAI Schema Pinning, Collector Tail Sampling & SRE Burn-Rate Alerts

- **Status:** Accepted
- **Date:** 2026-12-25
- **Ticket:** AEGIS-5

## Context and Problem Statement
OpenTelemetry's `gen_ai.*` semantic conventions remain at **Development** stability (subject to breaking attribute renames), while keeping 100% of healthy traces exhausts observability budgets during high-traffic spikes.

## Considered Options
1. **Head-based 5% sampling + static `5xx > 1%` alerts** — Drops 95% of rare error traces and causes alert fatigue on harmless spikes.
2. **Pinned `gen_ai.*` tracing + OTel Collector (`memory_limiter` -> `spanmetrics` -> `tail_sampling`) + Google SRE Multi-Window Burn-Rate Alerts** — Keeps 100% of errors, slow traces (>500 ms), fallbacks, and policy denials while dropping 95% of healthy baseline traces and anchoring SLO alerts on stable HTTP attributes.

## Decision Outcome
Chosen option: **Option 2**, with `promtool test rules` enforced in GitHub Actions CI for 99.9% 30-day SLO burn rates (`14.4x`, `6x`, `1x`, zero `for:` duration).

## Consequences
- **Good:** Fits comfortably inside Grafana Cloud Always Free (10K active series, 50 GB traces/month) while preserving 100% diagnostic fidelity on incidents.
- **Bad:** Scaling tail-sampling Collectors horizontally in Kubernetes requires a two-tier `loadbalancingexporter` routing spans by `TraceID` hash.

## Confirmation
Verified via `promtool test rules observability/slo-alerts-test.yml` (4/4 scenarios PASS in CI) and live Aspire Dashboard traces/metrics.