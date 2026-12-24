# Orchestra chat routing from prompt to payment

See [the Week 2 runbook](week2.md) for the execution contract, live checks and recovery.

The application uses a single Nemotron agent to understand a message. A local tool ranks the permitted chat models. The .NET gateway authorizes one answer at a time. If the first model declines a repeatable request before generating anything, Orchestra can try the next eligible model without asking Nemotron again.

## Run the short demo

From the repository root, run the following commands. They work with an empty database catalog and no provider keys.

```bash
cd src/ai-service
uv run --locked python agent_demo.py
```

The demo asks “Can you make it faster?” after a discussion about a Python function. It simulates NVIDIA's JSON reply and runs the real FastAPI signature checks, LangGraph nodes, LangChain tool and scoring code. Look for `CODING`, a first choice A with score `0.797` and a backup B with score `0.736`. These are synthetic candidates. This command stops before generation.

For the complete fallback demonstration, use the following commands from the repository root. You need uv, the .NET SDK from `global.json` and Docker or a dedicated test PostgreSQL instance as described in [the rehearsal guide](week1.md).

```bash
python scripts/week1.py
# Include all .NET regression tests as well
python scripts/week1.py --full
```

The runner starts a private FastAPI worker on loopback and uses disposable PostgreSQL databases. Its isolated test fixture supplies the catalog lookup and simulated provider HTTP responses. The planner, stream parser, gateway, database locks, credit ledger and settlement run through application code. No NVIDIA or OpenRouter account is necessary.

## Follow a real message through the system

```mermaid
flowchart TD
    A["User sends a message"] --> B[".NET checks access and signs a snapshot"]
    B --> C["Nemotron classifies the prompt"]
    C -->|Ambiguous| D["Request clarification"]
    C -->|Valid action| E["Local tool ranks eligible models"]
    E --> F[".NET validates the choice and reserves credits"]
    F --> G["Python adapter calls one model"]
    G -->|Answer and usage| H["Settle usage and release the balance"]
    G -->|Confirmed rejection| I{"Safe retry within the cap?"}
    I -->|Yes| J["Recheck the next eligible model"]
    J --> F
    I -->|No| K["Release hold and stop"]
    G -->|Unknown usage| L["Keep hold for reconciliation"]
```

1. **Accept the message.** A signed-in user posts `{"content":"Can you make it faster?"}` to `POST /api/v1/conversations/{conversationId}/messages` with a fresh `Idempotency-Key`. The client supplies the message. The server derives the identity, department, balance, provider and model. A replay with the same key and content returns the existing request. A changed prompt under that key conflicts.
2. **Build a trusted snapshot.** The gateway checks conversation ownership, the user's active status, department access, current model prices, quotas, health and available credits. It keeps up to 12 permitted completed user or assistant messages within the input limit. It prechecks that at least one healthy candidate could fit the context and budget. This can stop an impossible request before any classifier call.
3. **Send the signed plan request.** The private service receives the prompt and snapshot at `POST /internal/v1/plan`. The gateway signs the exact body, correlation ID and direction with HMAC-SHA256. The private service checks the service token, signature, schema and freshness. The snapshot lasts 60 seconds. Planning runs before credit locks are acquired.
4. **Classify once.** The LangGraph agent sends its routing instructions and a JSON object containing the current message and at most the last **two permitted messages** to [NVIDIA Nemotron](https://build.nvidia.com/nvidia/nemotron-3.5-lightning-30b-a3b/apireference). A user message followed by an assistant reply counts as two entries. The classifier gets no additional user IDs, balance, prices, catalog or policy fields. Any personal information the user typed in those messages is still visible to NVIDIA.
5. **Validate one action.** The agent accepts one structured JSON instruction through a strict Pydantic schema. The only tool it can request is `rank_models`. The agent invokes the LangChain tool locally. The application drops provider reasoning and never treats it as a user answer. The classifier has a 20-second deadline and the gateway allows 25 seconds for the private plan call.
6. **Rank and authorize.** The tool uses the entire trusted snapshot locally. It returns a ranked list, exclusion reasons and an ordered list of eligible backups. .NET verifies the signed response, checks candidate identities, priority and order, recomputes each estimate and checks the policy version again under short locks. Changed state can stop dispatch.
7. **Reserve and answer.** .NET records one public request, the user's message, a routing attempt and the top choice's reservation in PostgreSQL. After commit it sends exactly that approved model to `POST /internal/chat/stream`. Python redeems the signed one-use approval with .NET, resolves the credential reference locally, and passes the original prompt, permitted history and output limit to the provider adapter. The answering model receives the conversation rather than the classifier's JSON.
8. **Finish or switch.** One public stream carries the request ID, answering model, text and terminal event. A rejected candidate produces no misleading public model event. After a safe rejection .NET evaluates the signed backups in order. The same prompt and history must still be permitted. Every replacement receives a new private execution ID and reservation ID. Cancellation follows the current attempt.
9. **Settle.** The gateway uses reported token usage and the answering attempt's frozen prices. It records the response and consumption once and releases the unused reservation. For unknown usage it keeps the reservation for reconciliation and preserves available partial text. Reusing the completed request's idempotency key replays the saved result.

The agent plans and the gateway enforces spending. This separation lets the model propose intent without giving a language model the ability to debit a credit account or pick an arbitrary network destination.

## What Nemotron returns

A valid classification for the demo looks like this.

```json
{
  "tool": "rank_models",
  "taskCategory": "CODING",
  "complexity": "low",
  "retryable": true,
  "needsClarification": false
}
```

`CODING` requires both chat and coding capabilities. `GENERAL_PURPOSE` requires chat. Complexity is recorded separately. A request for clarification returns `422 NEEDS_CLARIFICATION` before any answer reservation. An invalid action, an extra field such as `modelId`, a truncated reply, an unavailable classifier or missing consent to enable it stops live planning. A classifier failure never silently changes the classification method.

## How the ranking tool picks a winner

The tool removes disabled, unauthorized, mismatched, unhealthy, oversized, unpriced or unaffordable candidates. The lowest policy priority number wins first. Within one priority group, a higher weighted score wins. An exact tie uses the smaller credit estimate and then the model ID.

| Category | Quality | Speed | Affordability |
| --- | ---: | ---: | ---: |
| Coding | 60% | 20% | 20% |
| General purpose | 40% | 25% | 35% |

Quality is the model tier divided by five. Speed is `max(0, 1 - latencyMs / 1000)` for a measurement in the last 24 hours and zero otherwise. Affordability is `max(0, 1 - estimatedCredits)`. The input bound counts UTF-8 bytes plus conservative framing. The estimate prices that input bound and the maximum output at the current per-million rates, converts USD to credits and rounds up to eight decimal places.

## What happens when a model fails

Suppose A is first at 1.00 credit, B is second at 1.20 and C is third at 0.90. If A returns a confirmed rate limit before generating an answer and the task is retryable, B runs next. If B costs 1.26, Orchestra skips B and considers C. If B also fails, the ceiling stays at 1.25. A zero-credit first choice permits only zero-credit backups.

The ceiling is **125% of the first estimated reservation**. Up to three total generation attempts are allowed, including the first. Skipped candidates do not count. The cap applies to the answer reservation. A classifier call is separate, can consume NVIDIA quota and is excluded from the answer ledger. No plan assumes unlimited free API access.

| Observed condition | Action |
| --- | --- |
| HTTP 429 or 404 before an answer starts | Release the rejected hold. Consider the next model. |
| HTTP 401, invalid provider configuration or connection failure before sending | Exclude the affected provider for this request. Consider a different provider. |
| Action marked unsafe to repeat, user cancellation, expired plan or exhausted options | Stop. Release any confirmed unused hold. |
| Output or usage already received | Never switch. Settle verified usage or retain the hold for reconciliation. |
| Post-send timeout, ambiguous server error, interrupted response or missing usage | Never resend automatically. Preserve the hold when a charge is uncertain. |
| Classifier unavailable or no eligible model | No generation reservation. Return an error before dispatch. |

Before each replacement the gateway locks the request and account, releases the rejected reservation, re-reads the current scope, history, health, pricing, quota and available balance, and reserves the replacement in the same transaction. It skips a revoked, repriced or rebound candidate. No provider network call runs inside that transaction.

## Enable live routing on your laptop

Start with [the application setup](development-setup.md) and the [local conversation API](conversations-local.md). Use the existing PostgreSQL migrations through [015_chat_execution.sql](../infrastructure/database/migrations/015_chat_execution.sql).

### 1. Configure both services

From the repository root on Linux, use the project path with `dotnet user-secrets`. If you already have a shared service token, keep it synchronized. To configure it, paste the same private value you placed in the Python environment when the following prompt appears.

```bash
read -rsp "Shared Orchestra service token " SERVICE_TOKEN
echo
dotnet user-secrets set "AiService:ServiceToken" "$SERVICE_TOKEN" --project src/backend/Orchestra.Api
unset SERVICE_TOKEN
dotnet user-secrets set "AiService:BaseUrl" "http://127.0.0.1:8000/" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiService:IntentMode" "nemotron" --project src/backend/Orchestra.Api
```

Keep the following entries in the ignored `src/ai-service/.env` file. Replace the placeholder values locally. Keep keys, the service token and the contents of this file off screen during a demo.

```dotenv
ORCHESTRA_AI_SERVICE_TOKEN=replace_with_same_private_service_token
ORCHESTRA_API_BASE_URL=http://localhost:5000
ORCHESTRA_NEMOTRON_ENABLED=true
NVIDIA_API_KEY=replace_with_nvidia_key
OPENROUTER_API_KEY=replace_with_openrouter_key
```

Live submissions default to `nemotron` on .NET. The Python opt-in is required because prompt text will go to NVIDIA even if OpenRouter ultimately answers. The agent uses `nvidia/nemotron-3.5-lightning-30b-a3b` at the fixed NVIDIA endpoint. Provider records for generation store credential reference names such as `OPENROUTER_API_KEY`. The Python service resolves the values.

To check only intent with the fixed example, run the following optional command. It sends one real classifier request to NVIDIA, which may consume quota. It does not need the .NET catalog and never requests a final answer. The label and order can differ from the offline fixture.

```bash
cd src/ai-service
uv run --locked python agent_demo.py --live-intent
```

### 2. Start the services

Start each terminal at the repository root.

```bash
# Terminal 1
dotnet run --project src/backend/Orchestra.Api --launch-profile http
```

```bash
# Terminal 2
cd src/ai-service
uv sync --locked
uv run --locked --env-file .env uvicorn main:app --host 127.0.0.1 --port 8000
```

### 3. Check the answering catalog

Run from `src/ai-service` in a third terminal.

```bash
uv run --locked python provider_smoke.py --list
uv run --locked python provider_smoke.py --check
```

| What you see | What to check |
| --- | --- |
| `Catalog unavailable` | Check the .NET process, database, API origin and shared service token. Restart after changing process settings. |
| `The catalog returned no enabled chat models` | The authenticated lookup succeeded with an empty list. API keys do not create model records. In Super Admin enable an active provider, an active `CHAT` model and an active enabled [routing policy](routing-policies.md). A department policy also needs an active department and enabled model assignment. |
| `ready: false` for one host | Check its credential reference, provider base URL and exact upstream model key. The check looks for NVIDIA and OpenRouter separately. Listing a model does not prove that it can generate. |
| `NO_ELIGIBLE_MODEL` | Check the user's department assignment, category, capabilities, context size, active USD pricing, funded account, quota and recent successful provider health test. |
| `PLANNER_UNAVAILABLE` | Check that Python loaded the opt-in and key, then verify the classifier with the optional live demo. Invalid or delayed classifier output also stops planning. |

For a coding example, set the model's coding capability to true and enable a `CODING` policy. To demonstrate an actual fallback, register at least two models eligible for the same category. As Super Admin, use `POST /api/v1/super-admin/providers/{providerId}/test` for each provider. The planner requires the latest recorded provider check within 24 hours to have succeeded. The smoke listing by itself does not write that health record.

### 4. Send a real chat

Sign in and create a conversation. In the chat UI, ask “Write a Python function to find duplicate invoice IDs.” Then send “Can you make it faster?” as a second message. Each new message may consume classifier quota and answer credits. For a direct API test use the [message endpoint example](conversations-local.md#test). Expect a single request ID, a model event for the answering model, token events, verified usage and a terminal event. Use the isolated fixture to demonstrate outages safely.

## What to show at scrum

| Presenter | Show | Explain |
| --- | --- | --- |
| Nimesha | `agent_demo.py` and the JSON example above | How the last two permitted messages resolve the follow-up, and how a prompt needing clarification stops before spending answer credits. |
| Anuruth | `orchestrator.py` and `Agent_limits_intent_history_and_preserves_answer_context` | How one agent calls one local tool and why the answering adapter receives more context than the classifier. |
| Chirath | `planning.py` and `Agent_skips_price_above_original_cap` | How policy priority and the three weights choose the first model. Explain why 1.26 is skipped when the first estimate is 1.00. |
| Kalmith | `provider_smoke.py --list` and `Agent_switches_to_another_provider_after_auth_rejection` | How a rejected credential excludes that provider. Distinguish simulated responses from confirmed live access. |
| Abishek | `Agent_accepts_25_percent_and_settles_once` and `Agent_holds_uncertain_charge` | How two attempts produce one usage record on success. Show the held balance when a charge is uncertain. |

In the exact-cap fixture, the account starts at 2 credits. The first model is rejected. The replacement reports 20 input and 10 output tokens. Its charge is 0.015, leaving 1.985 available and zero reserved. Contrast that with the uncertain fixture, where one attempt ends in `RECONCILIATION_REQUIRED`. The tests assert both outcomes.

## Source map

| File | Purpose |
| --- | --- |
| [orchestrator.py](../src/ai-service/orchestrator.py) | Defines the Nemotron prompt, strict action, LangGraph steps, LangChain ranking tool and backup list. |
| [main.py](../src/ai-service/main.py) | Authenticates signed requests, selects planning mode, looks up credentials and exposes streaming routes. |
| [planning.py](../src/ai-service/planning.py) | Validates snapshot data, estimates credits, filters and scores candidates. The existing regex classifier remains available for explicit offline previews. |
| [provider_models.py](../src/ai-service/provider_models.py) | Converts messages to provider requests, enables classifier reasoning, reads replies and distinguishes pre-generation failures. |
| [chat_orchestration.py](../src/ai-service/chat_orchestration.py) | Rebuilds the approved generation context, streams adapter events and reports a confirmed rejection to .NET. |
| [agent_demo.py](../src/ai-service/agent_demo.py) and [test_orchestrator.py](../src/ai-service/test_orchestrator.py) | Rehearse classification and test privacy, malformed actions, signatures and transport failures. |
| [ChatPlanClient.cs](../src/backend/Orchestra.Business/Conversations/ChatPlanClient.cs) and [ChatPlanningService.cs](../src/backend/Orchestra.Business/Conversations/ChatPlanningService.cs) | Build and sign the snapshot, verify the decision and recheck exact model bindings. |
| [ChatPreparationService.cs](../src/backend/Orchestra.Business/Conversations/ChatPreparationService.cs) | Handles duplicate submissions and commits the first reservation. |
| [ChatExecutionService.cs](../src/backend/Orchestra.Business/Conversations/ChatExecutionService.cs) and [ChatFallback.cs](../src/backend/Orchestra.Business/Conversations/ChatFallback.cs) | Execute one approved attempt at a time, recheck state and authorize safe replacements. |
| [ChatCredits.cs](../src/backend/Orchestra.Business/Conversations/ChatCredits.cs) and [AiRequestsService.cs](../src/backend/Orchestra.Business/AiRequests/AiRequestsService.cs) | Track each hold, settle reported usage and cancel the current attempt. |
| [agent_fixture.py](../scripts/agent_fixture.py) and [WeekOneTests.Agent.cs](../tests/Orchestra.Api.Tests/WeekOneTests.Agent.cs) | Simulate upstream responses and assert billing, cancellation, replay and fallback behavior against PostgreSQL. |

## Operating limits

The current setup assumes a single gateway process and a single Python worker for in-flight duplicate suppression and cancellation. Database locking still protects reservations across gateway instances. A crash during a provider call can require manual reconciliation. The system supports text generation. Any future external action tool needs its own side-effect and idempotency rules.

The existing `week1_demo.py` and `PreviewAsync` remain local, deterministic rehearsals. Setting `AiService:IntentMode` to `offline` explicitly selects rules for intent on actual submissions and disables automatic backup selection. An actual submission in this mode can still send a prompt to an answering provider. Use the isolated demos for a zero-network rehearsal.
