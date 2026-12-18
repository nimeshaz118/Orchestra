AI Service – Python Setup

For actual chat submissions read [the Nemotron routing guide](../../docs/agent-routing.md).
Enable `ORCHESTRA_NEMOTRON_ENABLED=true` and configure `NVIDIA_API_KEY` in the Python environment.
Run `uv run --locked python agent_demo.py` here for a simulated agent with no external calls.

See the [Week 1 rehearsal and private planning contract](../../docs/week1.md) for the signed dry run, ranking rules and provider checks.

This folder contains the Python AI service for the Orchestra project.

The project uses **uv** to manage the Python version, virtual environment, and dependencies. Please use the commands in this guide so everyone works with the same dependency versions.

## 1. Prerequisites

Install the following:

- Git
- Python 3.13 (uv can install and manage this for you)
- uv

### Install uv

**Linux / macOS**

```bash
curl -LsSf https://astral.sh/uv/install.sh | sh
```

**Windows (PowerShell)**

```powershell
powershell -ExecutionPolicy ByPass -c "irm https://astral.sh/uv/install.ps1 | iex"
```

After installation, restart the terminal if the `uv` command is not recognised, then verify:

```bash
uv --version
```

Official uv installation guide: https://docs.astral.sh/uv/getting-started/installation/

## 2. Open the AI service directory

From the repository root:

```bash
cd src/ai-service
```

Run the remaining commands in this directory (the directory containing `pyproject.toml`).

## 3. Set up Python and install dependencies

Install Python 3.13 through uv:

```bash
uv python install 3.13
```

The repository's `.python-version` file specifies the Python version for this project. If that file does not exist on your branch, create it with:

```bash
uv python pin 3.13
```

Create the virtual environment and install the project dependencies:

```bash
uv sync
```

`uv sync` reads `pyproject.toml` and `uv.lock`, creates the local `.venv` environment if needed, and installs the locked dependencies.

Verify the environment:

```bash
uv run python --version
uv run python -c "import fastapi, langchain, langchain_core, langgraph, dotenv; print('Python dependencies installed successfully')"
```

## 4. Current Python dependencies

The current `pyproject.toml` defines these runtime dependencies:

| Package | Purpose |
|---|---|
| `fastapi` | Build the AI service HTTP API |
| `langchain` | Work with LLMs, prompts and integrations |
| `langchain-core` | Core LangChain abstractions and interfaces |
| `langgraph` | Build stateful, multi-step AI workflows and agents |
| `python-dotenv` | Load configuration from environment files |
| `uvicorn` | Run the private FastAPI HTTP service |

The version constraints are maintained in `pyproject.toml`. `uv.lock` records the resolved versions so team members can install a consistent environment.

## 5. Adding a dependency

Do not install project packages with `pip install`. Add dependencies using uv so that both `pyproject.toml` and `uv.lock` are updated.

For example:

```bash
uv add package-name
```

## 6. Running Python commands

You do not have to activate the virtual environment manually. Prefix Python commands with `uv run`:

```bash
uv run python your_script.py
```

## 7. Running the private AI service

Put the service token and provider keys in `src/ai-service/.env` for local development. Match `ORCHESTRA_AI_SERVICE_TOKEN` to the .NET API's `AiService:ServiceToken`. For example:

```dotenv
ORCHESTRA_AI_SERVICE_TOKEN=replace_with_the_shared_service_token
ORCHESTRA_API_BASE_URL=http://localhost:5000
NVIDIA_API_KEY=replace_with_the_provider_key
NVIDIA_API_KEY_2=replace_with_the_second_provider_key
```

Register the public HTTPS base URL and the credential reference through the Super Admin API. The saved provider record supplies both values. Use a provider key name such as `NVIDIA_API_KEY_2` or `OPENROUTER_API_KEY`. Use `null` for an unauthenticated provider. FastAPI reloads local provider keys from `.env` on each test and can also read provider keys injected into its process environment. Keep internal service credentials separate from provider key variables. Keep the service on a private network when it runs on a separate host from the API.

Multiple provider records can use the same URL with separate keys. Each test uses the reference on the selected record.

```powershell
uv sync --locked
uv run --locked --env-file .env uvicorn main:app --host 127.0.0.1 --port 8000
```

Use the port configured by `AiService:BaseUrl` in the .NET API. Port `8000` matches the repository's development settings.

### Health checks

Call the Python service with the existing `Authorization: Bearer <service-token>` header.

- `GET /health/live` returns `200` with `{"status":"alive"}` while FastAPI can respond.
- `GET /health/ready` returns `200` with `{"status":"ready","eligibleProviderCount":1}` when at least one eligible provider responds with an approved chat model in its model list. It returns `503` with `{"status":"unready","eligibleProviderCount":0}` when there is no usable provider.

Set `ORCHESTRA_API_BASE_URL` to the ASP.NET Core origin reachable from Python. For the .NET `http` launch profile use `http://localhost:5000`. When running the `https` profile, use `https://localhost:7235` with a development certificate trusted by the Python host. Deploy both services on the private network and route `/internal/v1/readiness/providers` only to internal callers. ASP.NET Core reads the saved active providers, chat models and routing policies. Python resolves provider API keys locally, checks provider model lists, and returns only the readiness status and count.

### Private chat and cancellation

Run ASP.NET Core and FastAPI with the settings above. Restart both services after building the updated code. The .NET catalog must have an active provider, active chat model, and an enabled routing policy. Department-scoped policies also require an enabled model assignment for that department.

In Postman, send the requests below to `http://127.0.0.1:8000`. Select **Bearer Token** and enter the value of `ORCHESTRA_AI_SERVICE_TOKEN`. Add an `X-Correlation-Id` header such as `postman-chat-1`, and select **Body → raw → JSON**.

- `POST /internal/chat` returns the complete answer, selected model and provider IDs, and provider token usage when available.
- `POST /internal/chat/stream` uses the same body and emits `model`, `token`, and `usage` events followed by `completed`, `error`, or `cancelled`. Use a new `requestId` for each generation. Set `Accept: text/event-stream` when testing streaming.

```json
{
  "requestId": "7241a58a-204e-4b29-b79d-614b5f6eec4a",
  "userId": "a2cda601-6b52-4bdb-bf93-25d4dbe20568",
  "conversationId": "34ea8074-3d1f-4da6-8860-5c2e64975a7a",
  "message": "Explain what a readiness check does in one sentence.",
  "recentHistory": [],
  "permittedModelCandidates": [
    {
      "modelId": "5c29f58a-2dac-40f4-aeca-7ba362aa8724",
      "providerId": "44f48dd3-ec90-48ca-8195-523af733e009",
      "capabilities": {},
      "contextLimit": 4096,
      "creditRates": {}
    }
  ],
  "routingPolicy": {},
  "serviceRestrictions": {},
  "maxOutputTokens": 128
}
```

Replace the sample provider and model UUIDs with IDs of an active pair in the .NET catalog. In the application, ASP.NET Core supplies the authenticated user and conversation IDs and the pre-approved candidate list. Include `serviceRestrictions.departmentId` for a department-scoped model. Python checks the candidates against the current catalog and honors optional `allowedProviderIds`, `requiredCapabilities`, `maxInputTokens`, and `maxOutputTokens`. It uses the tighter context limit and a conservative estimate for input size. Candidates are tried in the supplied order, with `routingPolicy.preferredModelIds` taking priority when provided. Set `allowFallback` to `false` to disable trying the next candidate if a provider's local connection or credentials fail validation. Once a request has gone upstream, Python returns the result or failure for that attempt.

To cancel while generation is running, open a **second Postman tab** and send `POST /internal/requests/{requestId}/cancel` with the same request ID, service token, and correlation header. Use `{"reason":"user_cancelled"}` as the body. Other valid reasons are `client_disconnected`, `timeout`, and `administrative`. The response shows `cancellation_requested` while Python stops, `cancelled` after it stops, `completed` for an already-finished request, or `not_found` for an unknown request ID. An active cancellation returns any partial output and usage known at the time of the call.

Cancellation closes the upstream connection. The current provider adapter has no explicit provider-side cancellation operation, so `providerCancellationSupported` is `false`. Treat missing usage as unknown. ASP.NET Core owns credit settlement and reconciliation. The active registry and recent request IDs are held in memory. Run with one worker, or ensure each request and its cancellation reach the same Python process. Finished IDs are retained for up to 15 minutes with bounded capacity.

Run the Python tests with `uv run --locked python -m unittest -v`.
