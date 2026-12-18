# Conversation and chat endpoints (dev-nimesha)

The SQL migration is `infrastructure/database/migrations/011_conversation_chat.sql`. Apply it once after migrations 001–010. Conversation message entities and EF mappings are maintained manually; do not scaffold for this change.

Backend ownership follows the split projects: `Orchestra.Api` contains controllers and the HTTP/SSE response writer; `Orchestra.Business` contains conversation, notification, request, chat execution, and credit services plus their contracts; `Orchestra.DataAccess` owns the EF Core context and mappings; `Orchestra.Entities` owns the persisted models. Business services use the shared DbContext, consistent with the branch's other modules. The Python service still owns provider connections and cancellation of an active provider stream.

Next apply `infrastructure/database/migrations/012_notification_dismissal_and_ai_cancellation.sql` once. It adds `notification.dismissed_at` and `ai_request.cancellation_requested_at`, and installs `api_list_notifications`; it does not recreate existing tables or remove notification data. The new EF properties are mapped manually.

## Local configuration

Configure .NET user secrets for `src/backend/Orchestra.Api`:

```powershell
dotnet user-secrets set "AiService:BaseUrl" "http://127.0.0.1:8000/" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiService:ServiceToken" "choose-a-long-private-value" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:CreditsPerUsd" "100" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:MaxOutputTokens" "512" --project src/backend/Orchestra.Api
```

Set the **same** `ORCHESTRA_AI_SERVICE_TOKEN` in `src/ai-service/.env`, set `ORCHESTRA_API_BASE_URL=http://localhost:5000` for the local .NET API, and add a provider key such as `NVIDIA_API_KEY_PRIMARY`. Never commit the .env file. Provider DB rows hold `credential_reference=NVIDIA_API_KEY_PRIMARY`, not the key value.

## Sprint 05 credit and persistence design (S5-05)

- **Budget cap:** Use `model_selection_policy.maximum_cost_per_request` as an optional USD ceiling. A null value means no additional policy cap; available credits remain the hard spending limit. Preparation filters candidates against their worst-case estimate and the cap, records the selected policy and cap on `ai_request`, and reserves against the account. The default conversion is **100 credits per USD 1** (`AiChat:CreditsPerUsd=100`) and can be overridden by configuration.
- **Reservations:** Commit one request-wide worst-case reservation before dispatch. Current chat routing selects and persists one provider attempt before the provider call; it does not retry another provider after a provider call starts. Known usage consumes its charge and releases the unused reservation. A confirmed no-provider path releases the reservation.
- **Attempt history:** Keep `request_routing_attempt` as the per-provider-call record. Retain its request and attempt number, model/provider identity, pricing version, routing decision/reason, provider request ID, lifecycle status/timestamps, and known token usage, monetary cost, and credit reservation/consumption. Do not store provider credentials or raw prompts/responses in attempt metadata. Persist the task category and routing decision on the request so the decision remains auditable after policies change.
- **Uncertain charges:** Record an attempt with unknown usage as requiring reconciliation and leave its reservation held. Do not charge estimated usage or release the held amount until confirmed. An `ADMIN` or `SUPER_ADMIN` can resolve it through `POST /api/v1/admin/ai-requests/{requestId}/reconcile-usage`, recording confirmed token usage (or confirmed no charge) and a required audit note. Reconciliation appends consume/release ledger entries, records the actor and resolution, and is replay-safe; it never edits existing ledger rows. Usage above the reservation remains held for manual review.
- **Reconciliation body:** For confirmed usage send `{"confirmedNoCharge":false,"inputTokens":120,"outputTokens":40,"providerRequestId":"provider-id","note":"Confirmed from provider usage record ..."}`. For confirmed no charge send `{"confirmedNoCharge":true,"inputTokens":null,"outputTokens":null,"providerRequestId":"provider-id","note":"Provider confirmed no billable usage ..."}`. A retry with the same resolution is idempotent; a conflicting resolution is rejected.
- **Idempotency:** Link each attempt's consume/release ledger entries to that provider attempt. The initial reserve stays request-scoped because it is committed before Python selects a model. Use a stable unique key per request, attempt, and settlement action so replaying a settlement cannot bill twice. Keep ledger entries append-only; corrections use a new, uniquely keyed compensating entry. Keep `usage_record` as the request-level total; per-attempt pricing references preserve how that total was calculated across price versions. Set the aggregate `usage_record.pricing_id` to null when the total spans multiple pricing versions.

These S5-05 rules are implemented by migrations `014_chat_attempt_tracking.sql` and `015_chat_usage_reconciliation.sql`, request preparation, attempt persistence, settlement, and the administrative reconciliation endpoint. PostgreSQL integration tests exercise ledger states, duplicate-key races, known and unknown usage, and no-op budget rejection. They require `ORCHESTRA_TEST_ADMIN_CONNECTION` (or the API database user secret) to execute; without it, these tests are skipped.

There is no production dry-run API. A rejected preflight plan is expected to leave account balances, requests, messages, and ledger entries unchanged; the PostgreSQL test verifies the balances and record counts before and after a budget rejection. Seeded integration-test balances are test fixtures and are not evidence of production account opening balances.

Cancellation is implemented for **one ASP.NET instance and one Python worker**. The request is first recorded in PostgreSQL, then .NET calls the private Python `/internal/requests/{requestId}/cancel` route. A confirmed cancellation before the provider starts releases the entire reservation. If provider usage is reported, .NET settles actual usage and releases the balance. If usage is unknown, the request needs reconciliation and keeps its reservation. A 503 from the public cancel route means the durable cancellation flag was recorded but Python could not be reached; retry the POST. Several workers require shared cancellation signaling. If a process crashes between reserving credits and completing a request, a separate recovery process must reconcile the stranded reservation before production use.

`GET /api/v1/notifications` excludes rows where `dismissed_at IS NOT NULL` and returns only the signed-in user's inbox. Notification creation should continue storing optional structured `data` as JSONB; the inbox and dismissal endpoints only read or change notification visibility fields.

## Start both services

```powershell
cd src/ai-service
uv sync --locked
uv run --locked --env-file .env uvicorn main:app --host 127.0.0.1 --port 8000
```

In another terminal run `dotnet run --project src/backend/Orchestra.Api --launch-profile https`, or start Orchestra.Api in Visual Studio. PostgreSQL must be running and configured in the .NET connection string. The conversation API calls Python at `/internal/chat/stream`. Python uses the service token to look up permitted models at .NET's `/internal/v1/chat/models`.

## Test

1. Ensure the database has an ACTIVE CHAT model, ACTIVE provider, current USD model_pricing, enabled GENERAL_PURPOSE routing policy, an enabled department model for regular users, and a funded department or organization credit_account.
2. With a signed-in access token, POST `/api/v1/conversations` with `{"title":"Test"}`. Save the returned conversationId.
3. GET `/api/v1/conversations` and GET `/api/v1/conversations/{conversationId}`.
4. PATCH the conversation using `{"title":"Renamed","version":1}`. Use the latest version from the response on the next patch.
5. POST `/api/v1/conversations/{conversationId}/messages` with header `Idempotency-Key: test-1` and body `{"content":"Hello"}`. Accept `text/event-stream`; expect request, model, token and completed events.
6. GET `/api/v1/conversations/{conversationId}/messages`. Use nextCursor in the before query parameter for older messages.
7. DELETE the conversation. A repeated DELETE for the same owner returns 204.

## Additional notification and AI request checks

- `GET /api/v1/notifications/unread-count` returns `{ "unreadCount": 0 }` for an empty inbox.
- `PATCH /api/v1/notifications/{notificationId}/read` takes no body and returns the notification's read time. Repeating it preserves that time.
- `POST /api/v1/notifications/read-all` takes no body and returns `{ "updatedCount": 0, "readAt": "..." }` when nothing is unread.
- `DELETE /api/v1/notifications/{notificationId}` takes no body and soft deletes only the signed-in user's notification.
- `GET /api/v1/ai-requests/{requestId}` requires ownership of the underlying conversation and returns a safe lifecycle state.
- `POST /api/v1/ai-requests/{requestId}/cancel` takes no body. Run it while another client streams the request. It first returns `cancellation_requested` unless the request already finished or Python definitively confirms no provider request began. Poll GET for the final state. A finished request returns `completed` or `cancelled` on repeated cancellation.

Check another user's IDs (404), repeated reads and cancels, cancellation at the same time as completion, and cancellation when Python reports no usage. The latter must hold credits for reconciliation rather than treating an unknown charge as free.

Run the independent checks with `dotnet test` and `cd src/ai-service; uv run --locked python -m unittest test_chat.py`. Streaming usage depends on the selected provider supporting OpenAI-compatible `stream_options.include_usage`; verify that against your registered model. Confirm the provider usage field names (`input_tokens`/`output_tokens` at the AI-service boundary, normalized to `InputTokens`/`OutputTokens` in .NET) with the provider integration owner before production billing.

Sprint handoff: Kalmith's confirmation of those provider usage fields and a real environment's opening credit-account balances must be recorded outside the codebase; this environment has no configured PostgreSQL test connection or running Docker daemon.
