# Sprint 5 Week 1 planning and Friday rehearsal

For live submissions see [the Nemotron agent guide](agent-routing.md). This page covers the offline
preview. The rehearsal now also runs a simulated agent and safe fallback tests.

On Friday 18 December 2026, demonstrate the same catalog under two tasks and then a denial.
A preview cannot spend credits. The separate settlement tests change disposable fixture balances.

## Run the demo

From the repository root, use Python 3.13, uv, the .NET SDK in global.json and Docker with Linux
containers. The first run needs package downloads. The script creates a temporary PostgreSQL 17
container on loopback and a local FastAPI worker with a random service token. It stops both on exit.
Alternatively, set ORCHESTRA_TEST_ADMIN_CONNECTION to a dedicated test PostgreSQL connection
with permission to create disposable databases. Never point this at a production server.

```sh
python scripts/week1.py
```

This runs the offline demonstration, Python tests, and focused .NET and PostgreSQL checks. Use
`python scripts/week1.py --full` for the entire regression suite. Without .NET or PostgreSQL use
`python scripts/week1.py --python-only` and label the result as Python-only. No vendor keys are
needed for any of these three commands. Keep the detailed test output private.

| Speaker | Evidence to show | Check |
| --- | --- | --- |
| Nimesha | week1_demo.py and PlanEndpointTests | General selects B, coding selects A, ambiguity uses recent context. Repeated decisions match. |
| Anuruth | WeekOneTests, Dry_runs and Global_denial | Alpha can plan coding. Beta cannot. A state change before reservation stops the request. |
| Chirath | RankingTests and EligibilityTests | Both bounds fit at 2 credits. At 0.30 only B fits. At 0.29 neither fits. |
| Kalmith | RegistryTests, PrivateChatTests and CatalogTests | Show two adapter fixtures, one terminal event, missing usage, authentication and outages. |
| Abishek | WeekOneTests and Conversation_bills | Compare dry-run snapshots. Show a duplicate hold race, settlement, cancellation and a held unknown charge. |

## Decision record for the planning contract

ASP.NET Core owns identity, conversation ownership, authorization, prices and balances. The public
messages endpoint accepts content only. Extra model, provider, department and budget fields fail
deserialization. A plan is internal. Do not call the public messages endpoint for the no-spend demo.

1. ChatPlanningService.PreviewAsync reads an active owner, matching department, up to 12 completed
   turns, both policy categories, USD rates, metrics, current health and the department account
   (organization fallback). Only enabled department assignments and active chat models/providers
   are eligible. An explicit denial in either applicable scope vetoes an allow. Pick the lowest
   priority number then policy UUID per model/category. Missing context or overlapping effective
   prices exclude the model. A catalog above 32 distinct models fails closed.
2. ChatPlanClient posts the v1 snapshot to `/internal/v1/plan` with a private bearer token,
   X-Correlation-Id and X-Plan-Signature. Sign the exact UTF-8 bytes with HMAC-SHA256 using the
   service token and prefix `orchestra.plan.v1/request/{correlationId}\n`. Encode the MAC in
   lowercase hexadecimal. The response uses the direction `decision`. Use private TLS in deployment.
   The preview has a five-second deadline. Live agent planning has 25 seconds. The snapshot lifetime is 60 seconds.
3. The Python route validates the signature, IDs and contract. The offline preview runs classify, exclusion and score
   locally. No catalog lookup, probe, generation, database write or RAG operation occurs. The first
   item of ranked is the recommendation. The rest are alternatives, without spending authority.
   A stale snapshot returns HTTP 409 STALE_POLICY. An empty eligible set returns HTTP 422
   NO_ELIGIBLE_MODEL. Invalid signatures return 401. Malformed payloads return a redacted error.
4. The .NET client verifies the response signature. The gateway checks all returned choices against
   the snapshot, recomputes costs, and checks expiry, limits and pricing. For a real message,
   ChatPreparationService rechecks the snapshot and idempotency key under short database locks.
   It commits one selected attempt and one reservation before returning the single dispatch candidate.
   Existing private stream routes remain service-token protected. Live Nemotron plans can include
   eligible backups. Only the gateway can release a rejected hold and authorize another attempt.
   The offline preview never requests a switch.

For the full request and response examples, run this inside `src/ai-service` after syncing dependencies.

```sh
uv run --locked python week1_demo.py --json
```

## Proposed routing-v1 defaults for mentor review

Nimesha and Chirath should review the prompt fixtures and weights with the mentors. Anuruth
should confirm the health window and policy precedence. These are testable defaults pending review.

- Chat is implicit for a CHAT model unless explicitly disabled. Set `{"coding":true}` on coding
  models. Explicit coding actions win mixed prompts. An ambiguous edit inherits code only from
  the last two permitted turns. Otherwise it receives NEEDS_CLARIFICATION. Complexity is reported
  separately and cannot override eligibility.
- Input bound equals UTF-8 bytes plus 8 per turn including the prompt and 16 overall.
  Cap input at 32,000 and output at the configured limit up to 4,096. The sum must fit context.
  This is a conservative estimate. Verified provider usage is the billing source.
- Estimate USD from input and maximum output at their per-million rates, then multiply by
  credits per USD and round upward to eight decimal places. Reject a bound above the available funds or the remaining active quota. Use the department
  quota first, then the organization quota. Subtract net consumption in the UTC period and open holds.
- A successful stored provider check in the last 24 hours is required. Category latency uses
  the latest nonempty measurement window. Missing, future or older than 24 hours gives zero
  speed bonus. Quality is tier divided by five in .NET. Python gives missing quality zero.
  Speed is 1 minus latency in ms divided by 1,000. Affordability is 1 minus estimated credits
  divided by one credit. Clamp both to the range 0–1.
- Sort by ascending policy priority, descending weighted score, lower estimated credits then
  stable model UUID. Quality, speed and affordability weights are 60/20/20 for coding and
  40/25/35 for general. Weights are percentages.

To show the four simulated outage results on their own, run
`uv run --locked python week1_demo.py --health` in `src/ai-service`. Unauthenticated readiness
returns 401. Liveness stays 200 as the number of eligible providers drops from two to one to zero.
Readiness returns 200, 200 and then 503.

The synthetic reference uses 1,000 input and 500 output tokens at 100 credits per USD.
It provides normalized quality directly. The integration tests use database tiers and shorter prompts.

| Model | USD per million in / out | Quality | Latency | Upper bound | Coding | General |
| --- | --- | --- | --- | --- | --- | --- |
| A | 2 / 8 | 0.94 | 400 ms | 0.60 credits | 0.764 | 0.666 |
| B | 1 / 4 | 0.70 | 200 ms | 0.30 credits | 0.720 | 0.725 |

## Credits and recovery

Apply [migration 014](../infrastructure/database/migrations/014_planned_attempt.sql) once after
all 013 scripts. New attempts freeze the rate pair and pricing version. Old attempts retain null
metadata. Request, attempt, ledger and audit entries share the request or correlation ID. Audit
metadata excludes prompts and keys. A retried message key replays the original request. A changed
prompt with the same key fails. A confirmed pre-provider cancellation releases the hold. Uncertain
usage keeps the hold and partial text for reconciliation. Never replay a paid attempt to find its cost.

In the PostgreSQL race fixture, two simultaneous messages share one key. One dispatch survives.
A second race puts two different conversations against 0.50 credits. Only one secures a hold,
and cancelling twice restores exactly 0.50. In the duplicate-key test the hold is 0.4132. At 20 input and 10 output tokens the charge is 0.012, the refund is 0.4012
and 1.988 remains from 2 credits. A separate uncertain request retains 0.2062. The dry runs
leave two accounts at 2 available and 0 reserved, with no new requests, attempts or ledger entries.

## Provider access and operational limits

Kalmith owns the access check. Configure NVIDIA_API_KEY and OPENROUTER_API_KEY in the untracked
Python environment and use the same names as the registered credential references. Set
ORCHESTRA_API_BASE_URL to the .NET origin and match ORCHESTRA_AI_SERVICE_TOKEN with
AiService:ServiceToken. See [local setup](conversations-local.md). Run from src/ai-service.

```sh
uv run --locked python provider_smoke.py --list
uv run --locked python provider_smoke.py --check
```

The first command only reads the enabled .NET catalog. The second checks the NVIDIA and OpenRouter
model lists without sending a completion. A model listing cannot establish paid generation access.
The planner uses stored diagnostics. With Super Admin access, run the provider test for each approved
provider through `POST /api/v1/super-admin/providers/{providerId}/test` to refresh its health row.
Never display a secret or a bearer header. The [17 December evidence](sprint-05-week-01-provider-demo.md)
records four previous live calls. Only repeat live smoke tests in the approved environment with
permission to incur provider usage. The offline fixtures use simulated providers.

Run a single FastAPI worker for the in-memory cancellation registry. A shared registry and recovery
of stranded requests after a worker crash need separate deployment work. The live provider demo and
mentor review are separate from the automated results.
