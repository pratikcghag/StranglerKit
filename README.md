# StranglerKit

[![CI](https://github.com/pratikcghag/StranglerKit/actions/workflows/ci.yml/badge.svg)](https://github.com/pratikcghag/StranglerKit/actions/workflows/ci.yml)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e.svg)](LICENSE)

**An HTTP proxy that checks a rewritten service against the old one, using the requests your users already send.**

Put it in front of a legacy service and its replacement. Callers get their answer from one of them. StranglerKit repeats each GET on the other in the background, compares the JSON field by field, and sends all traffic back to the old service if too many answers differ.

![StranglerKit dashboard after an automatic rollback](docs/screenshots/command-center.png)

*Two local test services, one with a wrong overhead rate on every fourth job. The canary was rolled back at 80% parity.*

## Try It

```bash
# Demo with simulated backends, no setup needed
dotnet run --project src/StranglerKit.Web

# In front of two real services
dotnet run --project src/StranglerKit.Web -- \
  --Proxy:LegacyUrl=http://localhost:5001 \
  --Proxy:ModernUrl=http://localhost:5002 \
  --Proxy:CanaryPercent=10 \
  --Proxy:IgnoredFields:0=traceId
```

Then call `/proxy/<path>` instead of the service. `GET /proxy/jobs/42` goes to `<backend>/jobs/42`. The dashboard is at `/`.

## What Happens to a Request

```mermaid
flowchart LR
    CALLER["Caller"] --> PROXY["StranglerKit"]
    PROXY -- "GET, by canary share" --> A["Legacy or Modern"]
    PROXY -- "POST, PUT, PATCH, DELETE" --> LEGACY["Legacy only"]
    A -- "answer" --> CALLER
    PROXY -. "same GET, in the background" .-> B["The other one"]
    A --> DIFF["Compare"]
    B -.-> DIFF
    DIFF -- "parity below 95%" --> RB["Canary back to 0%"]
```

- **Callers never wait for the comparison.** It runs from a bounded queue after the answer is sent. When the queue is full, comparisons are dropped and counted.
- **Writes go to Legacy once.** They are never repeated and never sent to Modern.
- **A failing Modern service is hidden.** On a 5xx or no answer, the same GET is retried on Legacy and the failure counts against parity. If Modern breaks off halfway through an answer, the caller sees a dropped connection, because part of it is already sent.
- **Parity covers the last 100 comparisons.** Raising the canary after a rollback starts a new count.

Each point above has a test in [`HttpProxyTests`](tests/StranglerKit.Tests/HttpProxyTests.cs) that runs against real HTTP servers.

## Settings

| `Proxy:` setting | Default | Meaning |
| :--- | :--- | :--- |
| `LegacyUrl`, `ModernUrl` | none | The two services. Without both, the simulated demo runs. |
| `CanaryPercent` | `0` | Share of GET requests answered by Modern at startup |
| `MinParityPercent` | `95` | Roll back below this |
| `IgnoredFields` | none | JSON fields that are expected to differ |
| `NumericTolerance` | `0` | Largest allowed difference between two numbers |
| `TimeoutSeconds` | `30` | Time a backend has to answer |
| `MaxComparedBytes` | `1048576` | Larger responses are passed through without comparing |
| `ShadowQueueSize` | `256` | Comparisons that can wait |

## Before You Use It for Real

This is a young project and I do not know of anyone running it in production yet.

- **The dashboard has no login**, and it shows field values that differ. Keep it on a private network.
- **Only shadow GETs that have no side effects.** Shadow calls carry `X-Shadow-Request: true` so a backend can recognise them.
- Results live in memory, so each instance keeps its own count and a restart clears it.
- WebSockets are not supported, and backends are asked for uncompressed responses.

The reasoning is in [ADR 001](docs/adr/001-shadow-traffic-auto-rollback.md).

## Tests

```bash
dotnet test
```

## Author

Built by [Pratik C. Ghag](https://www.linkedin.com/in/pratik-ghag/). Licensed under [MIT](LICENSE).
