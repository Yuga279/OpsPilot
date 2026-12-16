# Cross-service contracts

Versioned machine-readable contracts are shared by the .NET API/worker,
Agent Runtime, and RAG API; therefore they live at repository root rather
than under one deployable. Human-readable plans and ownership rules remain in
[`docs/api-contracts/`](../docs/api-contracts/README.md).

Layout ([ADR 0013](../docs/adr/0013-api-conventions-and-contract-snapshots.md)):

- `public/opspilot-api.v1.json`: the public .NET API.
- `internal/<api>.v1.json`: one file per internal API (the RAG API, the Agent
  Runtime, and the .NET internal routes).

Producers generate these OpenAPI snapshots, and CI fails when a committed
snapshot is stale. Generating clients and types from them is not done yet
(the frontend `src/api/types.ts` is still hand-written; see the Phase 1.2 plan).

## Generators and how to regenerate

| Snapshot | Generator | Regenerate | Drift check |
| --- | --- | --- | --- |
| `public/opspilot-api.v1.json` | .NET API, OpenAPI document `v1` (`ContractDocuments.cs`) | `OPSPILOT_UPDATE_CONTRACTS=1 dotnet test backend/OpsPilot.Tests/OpsPilot.Tests.csproj --filter FullyQualifiedName~ContractSnapshotTests` | `ContractSnapshotTests` in `dotnet test` |
| `internal/opspilot-api-internal.v1.json` | .NET API, OpenAPI document `internal` (same command) | same command | `ContractSnapshotTests` in `dotnet test` |
| `internal/opspilot-rag.v1.json` | `ai-platform/rag-service/scripts/export_openapi.py` | from `ai-platform/`: `uv run --package opspilot-rag-service python rag-service/scripts/export_openapi.py` | same script with `--check` (CI python job) |
| `internal/opspilot-agent-runtime.v1.json` | `ai-platform/agent-runtime/scripts/export_openapi.py` | from `ai-platform/`: `uv run --package opspilot-agent-runtime python agent-runtime/scripts/export_openapi.py` | same script with `--check` (CI python job) |

On PowerShell set the variable first: `$env:OPSPILOT_UPDATE_CONTRACTS = "1"`.
Commit the regenerated files with the code change that caused them. Never edit
a snapshot by hand; the next check would fail.

Add a versioned schema only when its producer/consumer behavior is specified.
Contracts must define authentication, tenant/correlation/trace context,
timeouts, retryability, cancellation, idempotency, and error responses.
Do not expose LangGraph internal state or accept model-supplied tenant IDs.
