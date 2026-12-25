# ADR-0005: Stateless MCP 2026-07-28 Streamable HTTP & OAuth 2.1 Resource Server

- **Status:** Accepted
- **Date:** 2026-07-28 (Implemented 2026-12-25)
- **Ticket:** AEGIS-2, AEGIS-4

## Context and Problem Statement
Legacy 2024–2025 MCP revisions relied on stateful initialization handshakes, `Mcp-Session-Id` headers, and long-lived GET SSE streams that complicate horizontal gateway scaling. Furthermore, forwarding raw caller OAuth tokens downstream creates token-passthrough vulnerabilities.

## Considered Options
1. **Legacy stateful HTTP+SSE MCP** — Deprecated in 2026-07-28; requires sticky sessions across gateway replicas.
2. **Stateless MCP `2026-07-28` Streamable HTTP + OAuth 2.1 (RFC 8707 `aud`, RFC 9207 `iss`, CIMD)** — POST-only, header-routable, mandatory `server/discover`, per-request `params._meta` validation, and anti-token-passthrough header stripping.

## Decision Outcome
Chosen option: **Option 2 (Stateless MCP `2026-07-28` + Keycloak OAuth 2.1)** with `--features=cimd,resource-indicators`.

## Consequences
- **Good:** Fully stateless horizontal proxy scaling, strict `401`/`403` audience and scope enforcement (`mcp:read` vs `mcp:write`), and explicit rejection of removed methods (`initialize` -> `-32601`).
- **Bad:** Legacy MCP clients that omit `params._meta` receive `-32602` until upgraded (caught and hardened at the gateway edge during Milestone 4 testing).

## Confirmation
Verified with 3 Keycloak clients (`aegis-agent-client`, `readonly-agent-client`, `wrong-aud-client`) and Python MCP SDK v2 (`mcp>=2.2`).