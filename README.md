# StranglerKit

[![CI](https://github.com/pratikghag1089/StranglerKit/actions/workflows/ci.yml/badge.svg)](https://github.com/pratikghag1089/StranglerKit/actions/workflows/ci.yml)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e.svg)](LICENSE)

**Zero-risk Legacy ERP Strangler-Fig & Shadow-Traffic Parity Proxy** built with **.NET 9, Blazor Server, and xUnit**.

De-risks enterprise monolith-to-modern migrations by **mirroring live traffic**, running a **deep recursive semantic JSON diff** (ignoring volatile fields like `traceId` and timestamps), tracking **Legacy vs. Modern latency speedups**, and **automatically rolling canary traffic back to `0%` Legacy** the moment parity drops below SLA.

![StranglerKit Migration Command Center](docs/screenshots/command-center.png)

---

## Architecture

```mermaid
flowchart LR
    CLIENT["ERP Client / API Caller"] --> PROXY["StranglerKit Proxy\n(Canary Split 0%..100%)"]
    PROXY -- "Active / Shadow" --> LEGACY["Legacy ERP Monolith\n(~75ms avg)"]
    PROXY -- "Shadow / Canary" --> MODERN["Modern .NET 9 Service\n(~14ms avg)"]
    LEGACY --> DIFF["SemanticJsonDiffEngine\n(Ignored Fields + Tolerance)"]
    MODERN --> DIFF
    DIFF --> CB{"Parity >= 95%?"}
    CB -- "Yes" --> UI["Blazor Command Center\n(Live Parity & Latency)"]
    CB -- "No · Drift / 5xx" --> RB["Circuit Breaker\nAuto-Rollback -> 0% Legacy"]
```

---

## Why This Exists

Rewriting 15-year-old manufacturing ERP or financial backends (job costing, BOM quoting, overhead calculations) fails when teams cut over blindly. **StranglerKit** lets you prove mathematical output parity on real traffic before shifting production load:

- **Deep Semantic JSON Diff:** Pinpoints exact JSON paths (`$.breakdown.overheadAmount: 1945.20 -> 1875.73`) while ignoring non-deterministic fields (`traceId`, `generatedAtUtc`, `serverNode`).
- **Incremental Canary Cutover:** Shift traffic safely (`0% -> 10% -> 25% -> 50% -> 100%`) directly from the Blazor Command Center.
- **Automatic Circuit-Breaker Rollback:** Inject a simulated overhead/rounding regression in 1 click and watch the circuit breaker snap canary weight back to `0%` Legacy with an audit log entry.
- **Deterministic xUnit Coverage:** Pure diff engine & coordinator tests verify tolerances, missing fields, canary routing, and auto-rollback triggers.

---

## Quickstart

```bash
# Run the interactive Blazor Migration Command Center
dotnet run --project src/StranglerKit.Web

# Run the xUnit test suite
dotnet test --configuration Release
```

Try the **Auto-Rollback demo** in 3 clicks:
1. Open the dashboard (pre-seeded at `100%` parity with `25%` canary traffic).
2. Click **Inject Modern Rounding Bug**.
3. Click **Send Live Traffic (+35 Reqs)** and watch the field-level diffs appear and the circuit breaker snap canary traffic back to `0%` Legacy.

---

## Architecture Decision Records

- [ADR 001: Strangler-Fig Shadowing with Automated Circuit-Breaker Rollback](docs/adr/001-shadow-traffic-auto-rollback.md)

---

## Author

Built by **[Pratik C. Ghag](https://www.linkedin.com/in/pratik-ghag/)** — Technical Lead · Enterprise .NET, Blazor, SQL Server & Azure.
