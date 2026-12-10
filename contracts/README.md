# Cross-service contracts

Versioned machine-readable contracts are shared by the .NET API/worker,
Agent Runtime, and RAG API; therefore they live at repository root rather
than under one deployable. Human-readable plans and ownership rules remain in
[`docs/api-contracts/`](../docs/api-contracts/README.md).

Layout ([ADR 0013](../docs/adr/0013-api-conventions-and-contract-snapshots.md)):

- `public/opspilot-api.v1.json`: the public .NET API.
- `internal/<api>.v1.json`: one file per internal API (the RAG API, the Agent
  Runtime, and the .NET internal routes).

Producers generate these OpenAPI snapshots; consumers generate clients and
types from them. CI fails when a committed snapshot is stale.

Add a versioned schema only when its producer/consumer behavior is specified.
Contracts must define authentication, tenant/correlation/trace context,
timeouts, retryability, cancellation, idempotency, and error responses.
Do not expose LangGraph internal state or accept model-supplied tenant IDs.
