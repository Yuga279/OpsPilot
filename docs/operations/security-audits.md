# Security audits and accepted exceptions

CI runs three audits and fails on unresolved High or Critical findings (Phase 6, "CI dependency audits and secret
scanning"). Local results below are from 2026-12-15.

| Audit | CI job and command | Local result |
|---|---|---|
| npm | `dependency-audit`: `npm audit --audit-level=high` in `frontend/opspilot-web` | 0 vulnerabilities after bumping `vitest` |
| NuGet | `dependency-audit`: `dotnet list backend/OpsPilot.sln package --vulnerable --include-transitive`; the step fails on any High or Critical line | No vulnerable packages in any project |
| Python | `dependency-audit`: `uv export --locked --all-packages --no-hashes --no-emit-workspace`, then `uvx pip-audit==2.10.1 --disable-pip --no-deps` | 6 findings in 2 packages, all excepted below |
| Secrets | `secret-scan`: pinned gitleaks 8.28.0 (checksum verified) over the full history | No findings in the history reachable from `main`; see the note below |

## Fixed

- **npm, `tinypool` (critical, two advisories GHSA-5gmw-xhrv-c9v3 and GHSA-85c8-ppgw-ccpr) and `@vitest/mocker`
  (moderate).** Dev-only, pulled in by `vitest` 3.2.x. Fixed by bumping `vitest` to `^5.1.2`. `npm test` (72 tests),
  `npm run lint` and `npm run build` pass after the bump.

## Accepted exceptions

`pip-audit` does not report severity, so these are listed by advisory and ignored explicitly in the CI step
(`--ignore-vuln`). Revisit when a fixed release exists. Remove an exception from both this file and `ci.yml` together.

| Package | Advisory | Why it is accepted | Review |
|---|---|---|---|
| `orjson` 3.13.0 | PYSEC-2026-4403 (key-hash collision in `loads`), PYSEC-2026-4404 and PYSEC-2026-4406 (buffer overflow in `dumps`), PYSEC-2026-4405 (released `memoryview` passed to `loads`) | No fixed version is published. `orjson` is a transitive dependency of `langgraph-sdk` and `langsmith`; OpsPilot code does not call it, and no untrusted `memoryview` or list is handed to it by our code. LangSmith tracing is not enabled. | When `orjson` publishes a fix, run `uv lock --upgrade-package orjson` and delete the exceptions |
| `pytest` 8.4.2 | PYSEC-2026-1845 (predictable `/tmp/pytest-of-{user}` directory, local users on UNIX), fixed in 9.0.3 | Dev dependency only, never shipped in the container images. Exploitation needs another local user on the same machine; CI runners are single-user and ephemeral. The packages pin `pytest<9.0` on purpose. | Move to `pytest>=9.0.3` with the next dependency upgrade |

## Secret scanning note

Scanning every ref of the local clone finds three `generic-api-key` hits in `ai-platform/rag-service/.env.example`
at commit `c0630fe8`. That commit exists only on the local branch `main-local-history`; it is not reachable from `main`
or from this branch, so the CI scan (which checks out the pushed ref) does not see it. The hits have the shape of real
OpenRouter, Gemini and Pinecone keys. Treat those keys as compromised: revoke and rotate them, and do not push that
branch. The working tree scan (excluding `.venv`, `node_modules` and build output) finds nothing, and no
`.gitleaks.toml` allowlist is needed: the test fixtures (`Local_test_Only!42`, the `e2e-*` tokens) are not flagged.
