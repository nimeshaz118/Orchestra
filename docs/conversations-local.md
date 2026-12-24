# Conversation and chat endpoints

See the [Week 2 runbook](week2.md) for the signed execution contract and recovery commands.

The SQL migration is `infrastructure/database/migrations/011_conversation_chat.sql`. Apply it once after migrations 001–010. Conversation message entities and EF mappings are maintained manually; do not scaffold for this change.

Backend ownership follows the split projects: `Orchestra.Api` contains controllers and the HTTP/SSE response writer; `Orchestra.Business` contains conversation, notification, request, chat execution, and credit services plus their contracts; `Orchestra.DataAccess` owns the EF Core context and mappings; `Orchestra.Entities` owns the persisted models. Business services use the shared DbContext, consistent with the branch's other modules. The Python service still owns provider connections and cancellation of an active provider stream.

Next apply `infrastructure/database/migrations/012_notification_dismissal_and_ai_cancellation.sql` once. It adds `notification.dismissed_at` and `ai_request.cancellation_requested_at`, and installs `api_list_notifications`; it does not recreate existing tables or remove notification data. The new EF properties are mapped manually.

## Local configuration

Configure .NET user secrets for `src/backend/Orchestra.Api`:

```powershell
dotnet user-secrets set "AiService:BaseUrl" "http://127.0.0.1:8000/" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiService:ServiceToken" "choose-a-long-private-value" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:CreditsPerUsd" "1000" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:MaxOutputTokens" "512" --project src/backend/Orchestra.Api
```

Set the **same** `ORCHESTRA_AI_SERVICE_TOKEN` in `src/ai-service/.env`, set `ORCHESTRA_API_BASE_URL=http://localhost:5000` for the local .NET API, and add a provider key such as `NVIDIA_API_KEY_PRIMARY`. Never commit the .env file. Provider DB rows hold `credential_reference=NVIDIA_API_KEY_PRIMARY`, not the key value.

Apply all remaining 011–013 scripts followed by [migration 014](../infrastructure/database/migrations/014_planned_attempt.sql) and [migration 015](../infrastructure/database/migrations/015_chat_execution.sql)
before running the API. For NVIDIA and OpenRouter, use matching credential references and environment variables.
Check the registered providers through the Super Admin provider test endpoint within 24 hours of use.
A coding model also needs a CODING policy and the coding capability. Set a context limit for every model.

Real submissions use [Nemotron routing](agent-routing.md). Add `NVIDIA_API_KEY` and
`ORCHESTRA_NEMOTRON_ENABLED=true` to the Python environment. The classifier uses this key even
when a separate provider credential is selected for the answer. Configure `AiService:IntentMode` as
`nemotron` (default). The [Week 1 preview](week1.md) uses local rules. The gateway reserves the
chosen model's estimate before dispatch. Each authorized replacement gets a separate hold and
frozen rates. Confirmed usage is billed once.

Cancellation is implemented for **one ASP.NET instance and one Python worker**. The request is first recorded in PostgreSQL, then .NET calls the private Python `/internal/requests/{executionId}/cancel` route. A confirmed cancellation before the provider starts releases the entire reservation. If provider usage is reported, .NET settles actual usage and releases the balance. If usage is unknown, the request needs reconciliation and keeps its reservation. A 503 from the public cancel route means the durable cancellation flag was recorded but Python could not be reached; retry the POST. Several workers require shared cancellation signaling. If a process crashes between reserving credits and completing a request, follow the [operator recovery procedure](week2.md#safe-retry-and-recovery).

`GET /api/v1/notifications` excludes rows where `dismissed_at IS NOT NULL` and returns only the signed-in user's inbox. Notification creation should continue storing optional structured `data` as JSONB; the inbox and dismissal endpoints only read or change notification visibility fields.

## Start both services

```powershell
cd src/ai-service
uv sync --locked
uv run --locked --env-file .env uvicorn main:app --host 127.0.0.1 --port 8000
```

In another terminal run `dotnet run --project src/backend/Orchestra.Api --launch-profile https`, or start Orchestra.Api in Visual Studio. PostgreSQL must be running and configured in the .NET connection string. The conversation API calls Python at `/internal/chat/stream`. Python uses the service token to redeem the execution grant at `/internal/v1/chat/claim`. Set the public Accept header to `application/json` to exercise the non-streaming path.

## Test

1. Ensure the database has an ACTIVE CHAT model, ACTIVE provider, current USD model_pricing, enabled GENERAL_PURPOSE routing policy, an enabled department model for regular users, and a funded department or organization credit_account.
2. With a signed-in access token, POST `/api/v1/conversations` with `{"title":"Test"}`. Save the returned conversationId.
3. GET `/api/v1/conversations` and GET `/api/v1/conversations/{conversationId}`.
4. PATCH the conversation using `{"title":"Renamed","version":1}`. Use the latest version from the response on the next patch.
5. POST `/api/v1/conversations/{conversationId}/messages` with header `Idempotency-Key: test-1` and body `{"content":"Hello"}`. Accept `text/event-stream`; expect request, model, token, usage and completed events.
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

Run the independent checks with `dotnet test` and `cd src/ai-service; uv run --locked python -m unittest test_chat.py`. Streaming usage depends on the selected provider supporting OpenAI-compatible `stream_options.include_usage`; verify that against your registered model.
