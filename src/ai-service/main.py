import asyncio
import hmac
import json
import os
import re
from contextlib import closing
from datetime import UTC, datetime
from http.client import HTTPConnection, HTTPException as HttpClientError, HTTPSConnection
from pathlib import Path
from secrets import compare_digest
from typing import Annotated, Literal
from urllib.parse import urlsplit
from uuid import UUID

from dotenv import dotenv_values
from fastapi import Depends, FastAPI, Header, HTTPException, Request, Response
from pydantic import BaseModel, Field, TypeAdapter, ValidationError

from chat import ApprovedChat, approved_chat
from planning import PlanRequest, plan
from orchestrator import agent_plan, IntentUnavailable

from chat_orchestration import (
    CancelChatRequest,
    CancelChatResponse,
    ChatCatalogModel,
    ChatResponse,
    ChatStreamResponse,
    Generation,
    Generations,
    SelectedChat,
    complete_chat,
    select_chat,
)
from provider_models import (
    MAX_RESPONSE_BYTES,
    ProviderChatModel,
    ProviderConnectionRequest,
    ProviderEmbeddings,
    ProviderEndpoint,
    ProviderError,
)

app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None)
PROVIDER_ENV_FILE = Path(__file__).with_name(".env")
PROVIDER_KEY_PREFIX = re.compile(r"[A-Z][A-Z0-9_]*")
PROVIDER_KEY_SUFFIX = re.compile(r"(?:[A-Z0-9]+_)*")
RESERVED_KEY_PREFIXES = ("ORCHESTRA_", "LANGCHAIN_", "LANGSMITH_")
READINESS_CONNECT_TIMEOUT = 2
READINESS_PROVIDER_DEADLINE = 3


class CatalogTestRequest(ProviderConnectionRequest):
    model_key: str | None = Field(alias="modelKey", min_length=1, max_length=200)
    model_type: Literal["CHAT", "EMBEDDING"] | None = Field(alias="modelType")
    adapter: Literal["nvidia", "openai-compatible"] | None = None
    test_text: str | None = Field(default=None, alias="testText", min_length=1, max_length=200)
    test_max_output_tokens: int | None = Field(default=None, alias="testMaxOutputTokens", strict=True, ge=1, le=16)


class ReadinessProvider(ProviderConnectionRequest):
    model_keys: list[str] = Field(alias="modelKeys")


class ReadinessResponse(BaseModel):
    status: Literal["ready", "unready"]
    eligible_provider_count: int = Field(serialization_alias="eligibleProviderCount")


READINESS_PROVIDERS = TypeAdapter(list[ReadinessProvider])
CHAT_MODELS = TypeAdapter(list[ChatCatalogModel])
generations = Generations()
CorrelationId = Annotated[str, Header(alias="X-Correlation-Id", pattern=r"^[A-Za-z0-9._:-]{1,128}$")]


def require_service_token(authorization: Annotated[str | None, Header()] = None) -> str:
    token = os.getenv("ORCHESTRA_AI_SERVICE_TOKEN")
    if not token or not compare_digest((authorization or "").encode(), f"Bearer {token}".encode()):
        raise HTTPException(401, "Valid service credentials are required.")
    return token


ServiceToken = Annotated[str, Depends(require_service_token)]


def plan_signature(token: str, direction: str, correlation: str, body: bytes) -> str:
    prefix = f"orchestra.plan.v1/{direction}/{correlation}\n".encode()
    return hmac.digest(token.encode(), prefix + body, "sha256").hex()


@app.post("/internal/v1/plan")
async def plan_chat(request: Request, token: ServiceToken, correlation_id: CorrelationId,
                    x_plan_signature: Annotated[str | None, Header()] = None) -> Response:
    # Sign the exact bytes. Never expose validation inputs, server settings or credentials.
    body = bytearray()
    async for chunk in request.stream():
        if len(body) + len(chunk) > 2_000_000:
            raise HTTPException(413, "Plan too large.")
        body.extend(chunk)
    signature = plan_signature(token, "request", correlation_id, bytes(body))
    if not compare_digest(signature.encode(), (x_plan_signature or "").encode()):
        raise HTTPException(401, "Invalid plan signature.")
    try:
        value = PlanRequest.model_validate_json(body, by_alias=True, by_name=False)
    except ValidationError:
        raise HTTPException(422, "Invalid plan snapshot.") from None
    if str(value.correlation_id) != correlation_id:
        raise HTTPException(422, "Invalid correlation.")
    if value.intent_mode == "nemotron":
        try:
            decision = await agent_plan(value, provider_key)
        except (IntentUnavailable, HTTPException):
            raise HTTPException(503, "Intent classification is unavailable.") from None
    else:
        decision = plan(value, datetime.now(UTC))
    data = decision.model_dump_json(by_alias=True).encode()
    return Response(data, media_type="application/json",
                    status_code={"STALE_POLICY": 409, "NO_ELIGIBLE_MODEL": 422, "NEEDS_CLARIFICATION": 422}.get(decision.error, 200),
                    headers={"Cache-Control": "no-store", "X-Correlation-Id": correlation_id,
                             "X-Plan-Signature": plan_signature(token, "decision", correlation_id, data)})


def load_chat_models(body: ApprovedChat, token: str, correlation_id: str) -> list[ChatCatalogModel]:
    # The catalog is returned only when the same committed grant is claimed atomically.
    raw = request_catalog(token, "/internal/v1/chat/claim", correlation_id=correlation_id, body=body.claim())
    if raw is None:
        raise ValueError("The chat catalog could not be loaded.")
    return CHAT_MODELS.validate_json(raw)


async def prepare_chat(body: ApprovedChat, token: str, correlation_id: str) -> tuple[Generation, SelectedChat | None]:
    if not body.candidates:
        raise HTTPException(422, "At least one permitted chat model is required.")
    generation = generations.start(body.request_id)
    try:
        if generation.cancel_reason:
            return generation, None
        try:
            models = await asyncio.wait_for(asyncio.to_thread(load_chat_models, body, token, correlation_id),
                                            timeout=6)
        except (OSError, HttpClientError, ValueError):
            if generation.cancel_reason:
                return generation, None
            raise HTTPException(503, "The chat catalog is temporarily unavailable.") from None
        if generation.cancel_reason:
            return generation, None
        if body.expires_at <= datetime.now(UTC):
            raise HTTPException(422, "Expired execution approval.")
        return generation, select_chat(body, models, registered_endpoint)
    except asyncio.CancelledError:
        generation.cancel("client_disconnected")
        generations.finish(generation)
        raise
    except Exception:
        generations.active.pop(generation.request_id, None)
        raise


async def authorize(request: Request, token: str, correlation_id: str, stream: bool):
    try:
        body = await approved_chat(request, token, correlation_id, stream)
        return await prepare_chat(body, token, correlation_id)
    except HTTPException as error:
        # An active/duplicate ID may have started elsewhere. Never mark it as a safe release.
        if error.status_code in (413, 422, 503):
            error.headers = {**(error.headers or {}), "X-Orchestra-Provider-Started": "false"}
        raise


@app.post("/internal/v1/chat")
@app.post("/internal/chat")
async def generate_chat(request: Request, response: Response, token: ServiceToken,
                        correlation_id: CorrelationId) -> ChatResponse:
    response.headers["X-Correlation-Id"] = correlation_id
    response.headers["Cache-Control"] = "no-store"
    generation, chat = await authorize(request, token, correlation_id, False)
    try:
        return await complete_chat(generation, chat, response)
    finally:
        generations.finish(generation)


@app.post("/internal/v1/chat/stream", response_class=ChatStreamResponse)
@app.post("/internal/chat/stream", response_class=ChatStreamResponse)
async def generate_chat_stream(request: Request, token: ServiceToken,
                               correlation_id: CorrelationId) -> ChatStreamResponse:
    generation, chat = await authorize(request, token, correlation_id, True)
    return ChatStreamResponse(generations, generation, chat, media_type="text/event-stream",
                              headers={"Cache-Control": "no-cache, no-transform", "X-Accel-Buffering": "no",
                                       "X-Correlation-Id": correlation_id})


@app.post("/internal/v1/requests/{requestId}/cancel", dependencies=[Depends(require_service_token)])
@app.post("/internal/requests/{requestId}/cancel", dependencies=[Depends(require_service_token)])
async def cancel_chat(requestId: UUID, body: CancelChatRequest, response: Response,
                      correlation_id: CorrelationId) -> CancelChatResponse:
    response.headers["X-Correlation-Id"] = correlation_id
    return generations.cancel(requestId, body.reason)


@app.get("/health/live", dependencies=[Depends(require_service_token)])
def liveness() -> dict[str, str]:
    return {"status": "alive"}


@app.get("/health/ready", responses={503: {"model": ReadinessResponse}})
async def readiness(response: Response, token: Annotated[str, Depends(require_service_token)]) -> ReadinessResponse:
    response.headers["Cache-Control"] = "no-store"
    if os.environ.get("ORCHESTRA_NEMOTRON_ENABLED", "").lower() == "true":
        try:
            provider_key("NVIDIA_API_KEY")
        except HTTPException:
            response.status_code = 503
            return ReadinessResponse(status="unready", eligible_provider_count=0)
    try:
        providers = await asyncio.wait_for(asyncio.to_thread(load_readiness_providers, token),
                                           timeout=READINESS_CONNECT_TIMEOUT)
    except (OSError, HttpClientError, ValueError):
        providers = []

    eligible_count = 0
    if providers:
        tasks = [asyncio.create_task(asyncio.to_thread(provider_is_ready, provider)) for provider in providers]
        try:
            completed, _ = await asyncio.wait(tasks, timeout=READINESS_PROVIDER_DEADLINE)
            eligible_count = sum(task.result() for task in completed)
        finally:
            for task in tasks:
                task.cancel()

    if eligible_count == 0:
        response.status_code = 503
        return ReadinessResponse(status="unready", eligible_provider_count=0)
    return ReadinessResponse(status="ready", eligible_provider_count=eligible_count)


def load_readiness_providers(token: str) -> list[ReadinessProvider]:
    raw = request_catalog(token, "/internal/v1/readiness/providers")
    return READINESS_PROVIDERS.validate_json(raw) if raw is not None else []


def request_catalog(token: str, path: str, *, body: dict | None = None,
                    correlation_id: str | None = None) -> bytes | None:
    address = urlsplit(os.getenv("ORCHESTRA_API_BASE_URL", ""))
    if (address.scheme not in ("http", "https") or not address.hostname or address.username is not None
            or address.path not in ("", "/") or address.query or address.fragment):
        return None

    connection_type = HTTPSConnection if address.scheme == "https" else HTTPConnection
    timeout = 5 if path == "/internal/v1/chat/claim" else READINESS_CONNECT_TIMEOUT
    with closing(connection_type(address.hostname, address.port, timeout=timeout)) as connection:
        headers = {"Accept": "application/json", "Authorization": f"Bearer {token}"}
        if correlation_id is not None:
            headers["X-Correlation-Id"] = correlation_id
        if body is None:
            connection.request("GET", path, headers=headers)
        else:
            headers["Content-Type"] = "application/json"
            connection.request("POST", path, body=json.dumps(body), headers=headers)
        with connection.getresponse() as response:
            if path == "/internal/v1/chat/claim" and response.status == 409:
                raise HTTPException(409, "Execution already claimed.")
            if path == "/internal/v1/chat/claim" and response.status in (403, 404, 422):
                raise HTTPException(422, "The gateway denied execution.")
            if response.status != 200:
                return None
            raw = response.read(MAX_RESPONSE_BYTES + 1)

    return raw if len(raw) <= MAX_RESPONSE_BYTES else None


def provider_is_ready(provider: ReadinessProvider) -> bool:
    try:
        endpoint = registered_endpoint(provider, timeout_limit=READINESS_CONNECT_TIMEOUT)
        models = endpoint.request_json("models").get("data")
    except (HTTPException, ProviderError):
        return False
    return isinstance(models, list) and any(
        isinstance(model, dict) and model.get("id") in provider.model_keys for model in models
    )


@app.get("/internal/v1/health/ready", status_code=204, dependencies=[Depends(require_service_token)])
def maintenance_probe() -> Response:
    return Response(status_code=204)


@app.post("/internal/v1/catalog/test", status_code=204, dependencies=[Depends(require_service_token)])
def run_catalog_test(request: CatalogTestRequest) -> Response:
    if (request.model_key is None) != (request.model_type is None):
        raise HTTPException(422, "The test configuration is invalid.")

    endpoint = registered_endpoint(request)
    test_text = request.test_text or "Reply with OK."
    try:
        if request.model_key is None:
            if not isinstance(endpoint.request_json("models").get("data"), list):
                raise ProviderError(502, "The provider returned an invalid model list.")
        elif request.model_type == "CHAT":
            ProviderChatModel(endpoint, request.model_key, request.test_max_output_tokens or 16).invoke(test_text)
        else:
            ProviderEmbeddings(endpoint, request.model_key, request.adapter or "nvidia").embed_query(test_text)
    except ProviderError as error:
        raise HTTPException(error.status_code, str(error)) from None

    return Response(status_code=204)


def registered_endpoint(request: ProviderConnectionRequest, *, timeout_limit: int = 600) -> ProviderEndpoint:
    base_url = request.base_url.rstrip("/")
    try:
        address = urlsplit(base_url)
        _ = address.port
    except ValueError:
        raise HTTPException(422, "The configured provider endpoint is invalid.") from None
    if (address.scheme != "https" or not address.hostname or address.username is not None
            or address.query or address.fragment):
        raise HTTPException(422, "The configured provider endpoint is invalid.")

    token = provider_key(request.credential_reference) if request.credential_reference is not None else None
    return ProviderEndpoint(address, min(request.timeout_seconds, timeout_limit), token)


def is_provider_key_reference(reference: str) -> bool:
    # Treat the end of the reference like an underscore so the marker matches whole segments.
    prefix, marker, suffix = (reference + "_").rpartition("_API_KEY_")
    return bool(marker and PROVIDER_KEY_PREFIX.fullmatch(prefix) and PROVIDER_KEY_SUFFIX.fullmatch(suffix))


def provider_key(reference: str) -> str:
    if (len(reference) > 150 or reference.startswith(RESERVED_KEY_PREFIXES)
            or not is_provider_key_reference(reference)):
        raise HTTPException(422, "The credential reference must name a provider API key.")

    # Reload local provider keys when tested. Deployments can supply the same references via process env.
    try:
        values = dotenv_values(PROVIDER_ENV_FILE, interpolate=False) if PROVIDER_ENV_FILE.is_file() else {}
    except OSError:
        raise HTTPException(422, "The configured provider credential is unavailable.") from None
    token = values[reference] if reference in values else os.getenv(reference)
    if not token or not token.isascii() or any(character.isspace() for character in token):
        raise HTTPException(422, "The configured provider credential is unavailable.")
    return token
