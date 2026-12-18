# ADR 001: Strangler-Fig Shadowing with Automated Circuit-Breaker Rollback

## Status
Accepted

## Context
Rewriting legacy ERP modules (job costing, BOM quoting, financial calculations) via big-bang cutovers routinely causes silent calculation discrepancies in production. Manual QA rarely catches every edge case hidden in 15+ years of legacy business rules.

## Decision
Introduce a `.NET 9` Strangler-Fig proxy (`ShadowTrafficCoordinator`) that:
1. Mirrors live traffic between the Legacy monolith and the Modern `.NET 9` service.
2. Runs a deep recursive `SemanticJsonDiffEngine` that strips volatile metadata (`traceId`, `generatedAtUtc`, `serverNode`) and compares exact financial fields.
3. Enforces a rolling parity SLA (`MinParityThresholdPercent`, default `95%`): if semantic drift or `5xx` faults breach the threshold, the circuit breaker **automatically snaps canary weight to `0%` Legacy** and records an audit event.

## Consequences
- Teams can ship modern `.NET` replacements incrementally (`0% -> 10% -> 25% -> 50% -> 100%`) with mathematical proof of parity before retiring legacy endpoints.
- Production users are insulated from subtle rounding or formula regressions.
