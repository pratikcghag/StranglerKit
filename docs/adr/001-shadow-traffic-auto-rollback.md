# ADR 001: Shadow GET Requests and Roll Back on Drift

## Status
Accepted

## Context
Rewriting old ERP modules such as job costing or quoting often changes results in small ways nobody planned. Manual testing rarely covers every rule built up over the years. Real requests do.

## Decision
1. Answer the caller from one backend, then repeat the request on the other from a background queue.
2. Compare JSON field by field, skipping fields configured as ignored.
3. Set the canary to 0% when parity over the last 100 comparisons drops below the threshold, once there are at least 10.
4. Shadow GET requests only. Writes go to Legacy once.

## Consequences
- A slow or broken Modern service does not affect callers.
- Write endpoints need another way to be checked, for example by comparing the stored results.
- Every GET costs both backends a request, so Legacy needs spare capacity while the canary is on.
- Comparisons are lost when the queue is full or the app restarts. That is acceptable, because parity is a sample and not an audit log.
