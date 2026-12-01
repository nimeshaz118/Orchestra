# Conversation and chat endpoints (dev-nimesha)

The SQL migration is `infrastructure/database/migrations/011_conversation_chat.sql`. Apply it once after migrations 001–010. Conversation message entities and EF mappings are maintained manually; do not scaffold for this change.

## Local configuration

Configure .NET user secrets for `src/backend/Orchestra.Api`:

```powershell
dotnet user-secrets set "AiChat:BaseUrl" "http://127.0.0.1:8000/" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:ServiceToken" "choose-a-long-private-value" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:CreditsPerUsd" "1000" --project src/backend/Orchestra.Api
dotnet user-secrets set "AiChat:MaxOutputTokens" "512" --project src/backend/Orchestra.Api
```

Set the **same** `ORCHESTRA_AI_SERVICE_TOKEN` in `src/ai-service/.env` and add provider environment keys such as `NVIDIA_API_KEY`. Never commit the .env file. Provider DB rows hold `credential_reference=NVIDIA_API_KEY`, not the key value.

`1 USD = 1000 credits` is provisional. A chat reserves the maximum expected charge based on the chosen model's USD pricing, an input token budget and maximum output tokens. On confirmed usage, the app consumes the charge and releases the remainder. If the provider cannot report usage or the browser disconnects, the request is marked `RECONCILIATION_REQUIRED` and its reservation remains until a reconciliation workflow confirms actual billing. Coordinate this workflow with the credit/AI-request owner before production use.

## Start both services

```powershell
cd src/ai-service
uv sync --locked
uv run --locked --env-file .env uvicorn main:app --host 127.0.0.1 --port 8000
```

In another terminal run `dotnet run --project src/backend/Orchestra.Api --launch-profile https`, or start Orchestra.Api in Visual Studio. PostgreSQL must be running and configured in the .NET connection string. The private service routes are `/internal/v1/chat` and `/internal/v1/chat/stream`.

## Test

1. Ensure the database has an ACTIVE CHAT model, ACTIVE provider, current USD model_pricing, enabled GENERAL_PURPOSE routing policy, an enabled department model for regular users, and a funded department or organization credit_account.
2. With a signed-in access token, POST `/api/v1/conversations` with `{"title":"Test"}`. Save the returned conversationId.
3. GET `/api/v1/conversations` and GET `/api/v1/conversations/{conversationId}`.
4. PATCH the conversation using `{"title":"Renamed","version":1}`. Use the latest version from the response on the next patch.
5. POST `/api/v1/conversations/{conversationId}/messages` with header `Idempotency-Key: test-1` and body `{"content":"Hello"}`. Accept `text/event-stream`; expect request, model, token and completed events.
6. GET `/api/v1/conversations/{conversationId}/messages`. Use nextCursor in the before query parameter for older messages.
7. DELETE the conversation. A repeated DELETE for the same owner returns 204.

Run the independent checks with `dotnet test` and `cd src/ai-service; uv run --locked python -m unittest test_chat.py`. Streaming usage depends on the selected provider supporting OpenAI-compatible `stream_options.include_usage`; verify that against your registered model.
