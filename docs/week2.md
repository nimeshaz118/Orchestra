# Sprint 5 Week 2 • Python service and .NET gateway

The Week 2 implementation covers the non-RAG chat path. The two real provider samples and team sign-off are separate acceptance steps. The 25 Week 3 APIs are outside this change.

## Run the checks

Run commands from the repository root. Use Python 3.13, uv, the .NET SDK selected by `global.json` and Docker with Linux containers. On a machine with a dedicated PostgreSQL test server, you can set `ORCHESTRA_TEST_ADMIN_CONNECTION` to an account that can create and drop disposable databases instead of using Docker. Do not use production credentials.

```bash
python scripts/week2.py
```

The default command runs Python tests and .NET regression tests including PostgreSQL, a Kestrel gateway and FastAPI. The integrated tests use real JWT sessions, authenticated HTTP callbacks, SQL migrations and the credit ledger. The provider transport supplies simulated replies. The two live tests are intentionally skipped. The simpler Week 1 rehearsal still uses its isolated catalog fixture.

### Live NVIDIA and OpenRouter check

The following command contacts both providers and may consume quota. Each receives **one** fixed, short generation request with a maximum of 128 output tokens. The check uses deterministic local intent so that exactly two generation requests are planned. No user conversations or production balances are used.

1. Use [the environment template](../src/ai-service/.env.example) if you need a new file. In `src/ai-service/.env` set `NVIDIA_API_KEY` and `OPENROUTER_API_KEY`. Only the Python process needs provider credentials.
2. If your .NET catalog is empty, add `ORCHESTRA_NVIDIA_TEST_MODEL` and `ORCHESTRA_OPENROUTER_TEST_MODEL` with the exact IDs of two approved, low-cost chat models. The same two settings let you select a model if the catalog has multiple choices. Without these settings, the script can use a running local .NET catalog if `ORCHESTRA_API_BASE_URL` and `ORCHESTRA_AI_SERVICE_TOKEN` are set and exactly one model matches each endpoint and credential reference.
3. Run the following command. It checks both model lists before sending either sample.

```bash
python scripts/week2.py --live
```

The test starts an isolated database, the .NET gateway and the real FastAPI application on loopback. Each sample runs in a separate database through an owned conversation, a committed reservation, `POST /internal/chat`, a real provider adapter and settlement. It compares measured usage with the ledger and the user's usage summary. The test uses explicit **fixture prices** so it can verify the math independently of vendor billing. The evidence records test credits. The providers' own invoices are authoritative for actual charges.

Find two JSON lines in `TestResults/week2-live-<UTC>.jsonl`. Each contains the provider and model, internal request ID, outcome, counted attempts, measured token totals and test credit totals. Keep the file local. Never share keys, authorization headers, raw prompts or response text. Both checks must pass for the live gate. Missing usage, a failed preflight or only one record keeps the gate open. If billing is uncertain, inspect the provider's records before rerunning.

To check the classifier separately use `uv run --locked python agent_demo.py --live-intent` from `src/ai-service`. This extra command sends a sample to NVIDIA. It is separate from the two-provider check.

## Upgrade and start the application

1. Apply the repository migrations in order. On a database already running migration 014, apply [015_chat_execution.sql](../infrastructure/database/migrations/015_chat_execution.sql) once. The migration adds a table for approval digests, expiry, redemption time and latency. It preserves old requests, attempts and balances.
2. Follow the [local setup](agent-routing.md#enable-live-routing-on-your-laptop) for the matching .NET service token, Python `.env`, provider key references, prices, health and department policies. Live intent uses `AiService:IntentMode=nemotron`, `ORCHESTRA_NEMOTRON_ENABLED=true` and `NVIDIA_API_KEY`. The classifier receives the current prompt and at most two permitted history messages. The answering model can receive up to 12 permitted messages.
3. Upgrade .NET and Python together. The previous unsigned chat contract is retired. Drain older processes before restarting. Use one gateway instance and one Python worker for the in-memory cancellation registry.

```bash
# Terminal 1, from repository root
dotnet run --project src/backend/Orchestra.Api --launch-profile http
```

```bash
# Terminal 2, from repository root
cd src/ai-service
uv sync --locked
uv run --locked --env-file .env uvicorn main:app --host 127.0.0.1 --port 8000
```

Test `GET /health/live` and `GET /health/ready` on the Python port with the service bearer credential. Liveness checks the process. Readiness uses provider model lists and, when enabled, checks that the classifier credential is configured. Zero usable providers gives HTTP 503. One working provider can keep readiness green. Live generation access still needs the two explicit samples.

## Trace one request

```mermaid
sequenceDiagram
    participant U as User
    participant G as .NET
    participant D as PostgreSQL
    participant A as FastAPI
    participant P as Provider
    U->>G: Owned message and idempotency key
    G->>A: Signed plan and allowed snapshot
    A-->>G: Validated intent and ranked choices
    G->>D: Commit hold, attempt and approval digest
    G->>A: Signed JSON or streaming execution
    A->>G: Redeem exact request digest
    G->>D: Lock, recheck and claim once
    G-->>A: Approved catalog binding
    A->>P: Bounded prompt and permitted history
    P-->>A: Text and usage
    A-->>G: Normalized result or events
    G->>D: Persist response and settle or retain hold
    G-->>U: Final state and message ID
```

### Public contract

Use JWT authentication for the following routes. Keep the service bearer token private.

| Request | What to send or expect |
| --- | --- |
| `POST /api/v1/conversations/{id}/messages` | Supply `Idempotency-Key` and `{"content":"Write a Python function that sorts a list."}`. The server derives scope and selects the model. Additional model, provider or budget fields are rejected. |
| `Accept: text/event-stream` or default | Expect `request`, `model`, zero or more `token` events, `usage` when verified and exactly one terminal event on a connected stream. The terminal event is `completed`, `cancelled` or `error`. |
| `Accept: application/json` | The same endpoint uses private non-streaming generation. The public reply contains `requestId`, `model`, `answer`, `status` and `outcome`. The outcome includes verified usage and settlement when known. |
| `GET /api/v1/ai-requests/{requestId}` | Check `state` and `assistantMessageId`. An uncertain charge maps to `outcome_uncertain`. |
| `POST /api/v1/ai-requests/{requestId}/cancel` | The durable cancellation flag prevents a new attempt. Repeating a late cancel leaves a completed charge intact. |
| `GET /api/v1/conversations/{id}/messages` | Compare the assistant message ID, model, content and status with the request. Only completed messages enter future prompts. |
| `GET /api/v1/usage/summary?from=2026-12-21&to=2026-12-24` | Supply the actual UTC date range. Compare confirmed and uncertain credits with `/api/v1/credits/summary` and `/api/v1/credits/transactions`. |

### Private contract

- `POST /internal/v1/plan` validates the service bearer token, correlation ID and signed snapshot. The local preview is deterministic. The live agent makes a Nemotron call and invokes the ranking tool. [Agent details and scoring](agent-routing.md)
- `POST /internal/chat` and `POST /internal/chat/stream` require the bearer credential, `X-Correlation-Id` and `X-Execution-Signature`. The v1 aliases enforce the same contract. The signature covers the exact UTF-8 bytes plus a versioned prefix and correlation ID. The payload binds the public request ID, private execution ID, attempt, expiry, pricing version, policy, one model, response mode, prompt, history and limits.
- Python returns the verified body digest and IDs to `POST /internal/v1/chat/claim`. .NET locks the request and account, rechecks identity, scope, history, health, authorization, price, available balance, quota and expiry, then consumes the matching database grant exactly once. A digest mismatch, changed scope or replay cannot start generation. The response supplies the approved endpoint and credential reference.
- `POST /internal/requests/{executionId}/cancel` and its v1 alias share one bounded registry. The first execution ID is the public request ID. A replacement uses its routing attempt ID. Public status and cancellation always use the original request ID.

## Safe retry and recovery

A repeatable prompt may switch models after a confirmed no-charge rejection with no output, generation evidence or usage. The gateway revalidates candidates in the signed order and issues a new grant for each replacement. Each replacement must cost at most 125% of the original estimate. At most three generation attempts are allowed. A provider-wide authentication or connection failure excludes that provider. A post-send timeout, malformed stream, unknown billing or partial answer never triggers another generation.

| Evidence | Accounting and recovery |
| --- | --- |
| Rejected before generation or cancelled before dispatch | Release the unused reservation. A safe replacement may take a new hold in the same transaction. |
| Success or interrupted answer with verified usage | Use the actual attempt's frozen price version. Consume verified credits once and release the remainder. Save available text and its status. |
| Unverified charge or interrupted stream without final usage | Save available partial text. Keep the hold, mark the attempt `UNKNOWN` and preserve the request for reconciliation. |
| Process died with an expired unclaimed grant | The recovery command rechecks the attempt under lock, closes it and releases the unused hold. |
| Process died after redemption | A claim older than 15 minutes on an active attempt becomes `RECONCILIATION_REQUIRED`. Credits stay reserved. |

After a crash, stop interrupted workers and inspect the database and provider records. Run this operator command against the intended database using the normal API configuration. It exits without serving HTTP.

```bash
dotnet run --project src/backend/Orchestra.Api --launch-profile http -- --recover-abandoned-chat
```

Review `ai_request`, `request_routing_attempt`, `chat_execution_grant`, `usage_record`, `credit_ledger_entry` and `audit_log` using the request ID. Reconcile an unknown attempt with the provider using the model, timestamps and account. Keep the hold until billing is verified. Do not resubmit the prompt to estimate a charge. Escalate any manual credit adjustment to the authorized credit administrator. The recovery command does not infer missing token counts or adjust uncertain charges automatically.

## Sprint acceptance record

**Local run on 24 December 2026** — 72 Python tests and 225 .NET tests passed. The two explicit live tests were skipped. Public request `82a1e328-f615-4af1-b7db-95e91d4458c8` identifies the synthetic coding example from this run. Each rerun creates fresh IDs in temporary databases.

The workspace had no fresh NuGet feed access. The .NET SDK compiler built the changed business, API and test assemblies against the existing project dependencies. VSTest ran the compiled suite against a local PostgreSQL instance. The laptop runner uses the normal `dotnet test` command and can create PostgreSQL in Docker. A clean NuGet restore and the laptop's provider access still need verification in the target environment.

The following entries map to the 15 Python rows of the Sprint 5 workbook. Evidence comes from the 24 December local run using Python 3.13, .NET 10, real PostgreSQL 17, local HTTP and simulated provider transport. The release commit can be identified by running `git log -1 --format=%H -- docs/week2.md` on the delivered branch. A test pass records observed behavior. It does not confer mentor sign-off.

| Check | Owner | Local result | Reproducible evidence |
| --- | --- | --- | --- |
| Classification | Nimesha | Pass | `test_planning.py` repeats signed previews without external calls. `test_orchestrator.py` checks the two-message classifier boundary. |
| Eligibility | Anuruth | Pass | `Global_denial_quota_price_and_health_each_prevent_reservation` plus department and capability exclusions. |
| Ranking | Chirath | Pass | `RankingTests` checks weights, tie breaks, stale latency and credit rounding. |
| Service health | Kalmith | Pass | `CatalogTests` checks invalid tokens, missing configuration and two, one or zero usable provider options. |
| Two providers | Kalmith | **Pending live samples** | Run `python scripts/week2.py --live` with approved credentials. The two simulated adapter responses cannot close this gate. |
| Execution | Nimesha | Pass | `AuthorizationTests` plus `Week2_grant_requires_commit_exact_bytes_and_single_use`. |
| Public dispatch | Anuruth | Pass | `Week2_public_json_stream_status_history_and_credits` verifies the JWT owner, both categories and foreign access denial. |
| Streaming | Kalmith | Pass | `PrivateChatTests` covers malformed data, partial output, conflicting usage, termination and cancellation. |
| Cancellation | Anuruth | Pass | `Week2_cancel_in_progress_preserves_usage_and_partial_text` verifies a second cancellation and a foreign user. |
| Request history | Anuruth | Pass | Public tests match assistant message IDs to status, including saved partial output after an unknown charge. |
| Usage | Chirath | Pass with fixtures | Two requests used 0.018 credits in total. The API summary, two consume entries, four messages and 1.982 remaining credits agreed. Recheck both live traces before sign-off. |
| Concurrency | Abishek | Pass | `Two_conversations_compete_for_one_hold_and_release_once`, concurrent duplicate submission and changed-body conflict tests. |
| Fallback | Nimesha | Pass | `Week2_public_fallback_partial_and_unknown` verifies an authorized replacement, a known partial charge and an uncertain hold. `Agent_cap_never_compounds` checks the original ceiling. |
| Audit and recovery | Abishek | Pass | `Attempt_migration_preserves_existing_history` and both `Week2_grant_` tests cover existing data, clean databases, expired unclaimed holds and abandoned claimed executions. Public tests check redacted audit records. |
| Python sign-off | Nimesha | **Open** | Attach both real provider outcomes, review the commit with the team and record unresolved findings before accepting the milestone. |

### Scrum demonstration

Use the detailed test names in the table to find the relevant output. Start with the general and coding requests, then show the confirmed retry and the uncertain outcome.

- **Nimesha** explains the agent and why the same authorized decision is required for both response modes. Show an altered execution body returning an error.
- **Kalmith** shows the normalized adapter stream, the redacted live records when available and the cancellation cleanup test. Identify simulated calls explicitly.
- **Chirath** compares expected rank and spend to the actual usage totals. A 20-input, 10-output coding answer at 2 and 8 USD per million tokens, converted at 100 credits per USD, costs 0.012 credits. The 1.2× replacement costs 0.0144.
- **Anuruth** shows the signed-in user's request, corresponding history and status, the foreign user's 404, and the failed approval after a quota change.
- **Abishek** shows a single debit per settled attempt and the separate retained hold for unknown usage. Explain why the recovery command checks grant redemption before releasing funds.

### Code map

| Area | Files |
| --- | --- |
| Signed approvals and private endpoints | [chat.py](../src/ai-service/chat.py), [main.py](../src/ai-service/main.py), [ChatGrants.cs](../src/backend/Orchestra.Business/Conversations/ChatGrants.cs) |
| Full and streaming generation | [chat_orchestration.py](../src/ai-service/chat_orchestration.py), [ChatEvents.cs](../src/backend/Orchestra.Business/Conversations/ChatEvents.cs), [ChatExecutionService.cs](../src/backend/Orchestra.Business/Conversations/ChatExecutionService.cs) |
| Billing and recovery | [ChatCredits.cs](../src/backend/Orchestra.Business/Conversations/ChatCredits.cs), [ChatFallback.cs](../src/backend/Orchestra.Business/Conversations/ChatFallback.cs), [ChatRecovery.cs](../src/backend/Orchestra.Business/Conversations/ChatRecovery.cs) |
| Test and live runners | [week2.py](../scripts/week2.py), [live_check.py](../src/ai-service/live_check.py), [public HTTP tests](../tests/Orchestra.Api.Tests/WeekTwoTests.cs), [grant tests](../tests/Orchestra.Api.Tests/WeekTwoGrantTests.cs), [live samples](../tests/Orchestra.Api.Tests/WeekTwoLiveTests.cs) |
