# ADR-0002: MIT WolverineFx v6 & Transitive Microsoft.Extensions.Http.Resilience Licensing

- **Status:** Accepted
- **Date:** 2026-12-25
- **Ticket:** AEGIS-3, AEGIS-4

## Context and Problem Statement
Between 2025 and November 2026, staple .NET distributed libraries introduced commercial runtime keys (`MassTransit v9`, `MediatR`) and a binary Open Source Maintenance Fee (`Polly` direct next-major references). We need a zero-cost, commercially clean .NET 10 stack with transactional outbox and durable timer support.

## Considered Options
1. **MassTransit v9 + direct Polly** — Commercial runtime license required for MassTransit v9; direct next-major Polly references incur OSMF above $20K product revenue.
2. **Dapr Sidecar + Custom Outbox** — Strong polyglot durability, but adds sidecar deployment overhead for local Windows dev.
3. **WolverineFx v6 (MIT) + `Microsoft.Extensions.Http.Resilience` (Transitive Polly v8)** — MIT-licensed EF Core PostgreSQL transactional outbox and durable scheduler; transitive Polly consumption via Microsoft.Extensions is explicitly exempt from Polly's OSMF.

## Decision Outcome
Chosen option: **Option 3 (WolverineFx v6 + `Microsoft.Extensions.Http.Resilience`)**, targeting `.NET 10 LTS` (supported through Nov 14, 2028).

## Consequences
- **Good:** Zero runtime license keys, single-transaction PostgreSQL outbox + fail-closed durable timers, and zero extra sidecar processes locally.
- **Bad:** Couples durable workflow scheduling to PostgreSQL rather than an external orchestration cluster like Temporal or Dapr.

## Confirmation
Verified via NuGet package manifest (`WolverineFx 6.67.1`, `Microsoft.Extensions.Http.Resilience 10.11.0`) and Milestone 4 fail-closed timer test (`EXPIRED` after 8s deadline).