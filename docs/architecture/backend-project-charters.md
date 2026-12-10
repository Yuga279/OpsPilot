# .NET backend project charters

The .NET backend is a modular monolith. Business modules live inside the
existing projects; the API and worker remain separate deployables.

| Project | Owns | Must not own |
|---|---|---|
| `OpsPilot.Domain` | Domain entities, value objects, invariants, domain events, and module-level rules. | SQL, HTTP, provider SDKs, or UI concerns. |
| `OpsPilot.Application` | Use cases, commands/queries, validation, authorization requirements, and ports. | ASP.NET endpoints, SQL implementations, or provider clients. |
| `OpsPilot.Infrastructure` | SQL persistence, migrations, outbox storage, health checks, and implementations of persistence/time/security ports. | Business policy or outbound Python/provider client behavior. |
| `OpsPilot.Integrations` | Typed outbound clients/adapters for RAG, Agent Runtime, and other external services. | Business data ownership, approval decisions, or persistence. |
| `OpsPilot.Api` | Public/internal HTTP composition, auth middleware, CORS, API contracts, and request-to-use-case mapping. | Domain business rules or direct provider SDK access. |
| `OpsPilot.Worker` | Durable outbox dispatch, scheduling, leases, retry boundaries, and use-case invocation. | LLM reasoning, policy authority, approvals, or schema migrations. |

Organize future code by business module (`Incidents`, `Knowledge`,
`Investigations`, `Remediation`, `Simulation`, `Audit`) within each project.
Create module code and architecture tests with the feature that first needs
it; do not add empty placeholder projects or duplicate module abstractions.

## Ownership boundaries

- .NET owns tenant context, business state, policy, approvals, simulated
  mutations, and audit.
- The Agent Runtime proposes typed hypotheses/actions and generates language;
  it does not authorize or execute them.
- The simulator and simulated evidence source share one deterministic state
  owner in .NET.
- Python services receive authenticated, versioned internal contracts and do
  not become a second source of business truth.
