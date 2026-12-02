"""Private chat proxy. Provider credentials stay inside the AI service."""
import json
import socket
import threading
from http.client import HTTPException as HttpClientError
from time import monotonic
from typing import Literal
from urllib.parse import urlsplit

from fastapi import HTTPException
from fastapi.responses import StreamingResponse
from pydantic import BaseModel, Field

from provider_models import ProviderEndpoint, ProviderError, PublicHTTPSConnection

MAX_PROVIDER_LINE = 256_000
PENDING_TTL_SECONDS = 120
_registry_lock = threading.Lock()
_active: dict[str, "ActiveGeneration"] = {}
_pending: dict[str, float] = {}


class ActiveGeneration:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.cancelled = threading.Event()
        self.connection: PublicHTTPSConnection | None = None
        self.provider_started = False
        self.partial = ""
        self.usage: dict | None = None
        self.completed = False


def _prune_pending() -> None:
    cutoff = monotonic() - PENDING_TTL_SECONDS
    for request_id, created in list(_pending.items()):
        if created < cutoff:
            del _pending[request_id]
    # Bound memory if many authenticated cancels arrive for unknown IDs.
    while len(_pending) > 1024:
        del _pending[next(iter(_pending))]


def cancel_generation(request_id: str) -> dict:
    with _registry_lock:
        _prune_pending()
        generation = _active.get(request_id)
        if generation is None:
            _pending[request_id] = monotonic()
            return {"requestId": request_id, "state": "not_found",
                    "providerCancellationSupported": False,
                    "providerStarted": None, "partialOutput": None, "usage": None}

    with generation.lock:
        if generation.completed:
            state = "completed"
        else:
            generation.cancelled.set()
            state = "cancellation_requested" if generation.provider_started else "cancelled"
        connection = generation.connection
        result = {"requestId": request_id, "state": state,
                  "providerCancellationSupported": False,
                  "providerStarted": generation.provider_started,
                  "partialOutput": generation.partial or None,
                  "usage": generation.usage}

    # The provider may still bill; shutting down our socket is best effort.
    if state != "completed" and connection is not None:
        try:
            if connection.sock is not None:
                connection.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
    return result


def _register_generation(request_id: str) -> ActiveGeneration:
    with _registry_lock:
        _prune_pending()
        if request_id in _active:
            raise ProviderError(409, "Duplicate request ID.")
        generation = ActiveGeneration()
        if _pending.pop(request_id, None) is not None:
            generation.cancelled.set()
        _active[request_id] = generation
        return generation


class ChatInputMessage(BaseModel):
    role: Literal["user", "assistant", "system"]
    content: str


class SelectedProvider(BaseModel):
    model_id: str = Field(alias="modelId")
    display_name: str = Field(alias="displayName")
    model_key: str = Field(alias="modelKey")
    base_url: str = Field(alias="baseUrl")
    credential_reference: str | None = Field(alias="credentialReference")
    timeout_seconds: int = Field(alias="timeoutSeconds", ge=1, le=600)


class PrivateChatRequest(BaseModel):
    request_id: str = Field(alias="requestId")
    messages: list[ChatInputMessage] = Field(min_length=1, max_length=13)
    candidate: SelectedProvider
    max_output_tokens: int = Field(alias="maxOutputTokens", ge=1, le=4096)


def endpoint_for(request: PrivateChatRequest) -> ProviderEndpoint:
    # Reuse main.py's validation of provider API key references.
    from main import provider_key

    candidate = request.candidate
    address = urlsplit(candidate.base_url.rstrip("/"))
    try:
        _ = address.port
    except ValueError as error:
        raise HTTPException(422, "Invalid provider endpoint.") from error

    if (address.scheme != "https" or not address.hostname or
            address.username or address.password or address.query or address.fragment):
        raise HTTPException(422, "Invalid provider endpoint.")

    credential = (provider_key(candidate.credential_reference)
                  if candidate.credential_reference else None)
    return ProviderEndpoint(address, candidate.timeout_seconds, credential)


def provider_payload(request: PrivateChatRequest, streaming: bool) -> dict:
    payload = {
        "model": request.candidate.model_key,
        "messages": [{"role": item.role, "content": item.content}
                     for item in request.messages],
        "max_tokens": request.max_output_tokens,
        "stream": streaming,
    }
    if streaming:
        payload["stream_options"] = {"include_usage": True}
    return payload


def usage_from(value: dict) -> dict:
    usage = value.get("usage")
    if not isinstance(usage, dict):
        raise ProviderError(502, "Provider usage was not reported.")
    input_tokens = usage.get("prompt_tokens")
    output_tokens = usage.get("completion_tokens")
    if (type(input_tokens) is not int or type(output_tokens) is not int or
            input_tokens < 0 or output_tokens < 0):
        raise ProviderError(502, "Provider usage is invalid.")
    return {"inputTokens": input_tokens, "outputTokens": output_tokens}


def nonstream_chat(request: PrivateChatRequest) -> dict:
    endpoint = endpoint_for(request)
    try:
        data = endpoint.request_json("chat/completions", provider_payload(request, False))
        choices = data.get("choices")
        if not isinstance(choices, list) or not choices or not isinstance(choices[0], dict):
            raise ProviderError(502, "Invalid provider reply.")
        message = choices[0].get("message")
        if not isinstance(message, dict) or not isinstance(message.get("content"), str):
            raise ProviderError(502, "Invalid provider reply.")
        return {"requestId": request.request_id, "modelId": request.candidate.model_id,
                "text": message["content"], "usage": usage_from(data)}
    except ProviderError as error:
        raise HTTPException(error.status_code, str(error)) from None


def event(name: str, payload: dict) -> str:
    return f"event: {name}\ndata: {json.dumps(payload, separators=(',', ':'))}\n\n"


def stream_chat(request: PrivateChatRequest) -> StreamingResponse:
    endpoint = endpoint_for(request)
    address = endpoint.address

    def generator():
        generation = None
        connection = None
        try:
            generation = _register_generation(request.request_id)
            connection = PublicHTTPSConnection(address.hostname, address.port,
                                               timeout=endpoint.timeout_seconds)
            with generation.lock:
                generation.connection = connection
                cancelled_before_send = generation.cancelled.is_set()
                if not cancelled_before_send:
                    generation.provider_started = True
            if cancelled_before_send:
                yield event("cancelled", {"usage": {"inputTokens": 0, "outputTokens": 0},
                                          "partialOutput": "", "providerStarted": False})
                return
            headers = {"Accept": "text/event-stream", "Content-Type": "application/json"}
            if endpoint.api_key is not None:
                headers["Authorization"] = f"Bearer {endpoint.api_key}"
            connection.request("POST", f"{address.path}/chat/completions",
                               json.dumps(provider_payload(request, True)), headers)
            response = connection.getresponse()
            if response.status != 200:
                raise ProviderError(502, "Provider rejected chat.")
            usage = None
            finished = False
            while True:
                if generation.cancelled.is_set():
                    break
                raw = response.readline(MAX_PROVIDER_LINE + 1)
                if not raw:
                    break
                if len(raw) > MAX_PROVIDER_LINE:
                    raise ProviderError(502, "Provider event is too large.")
                line = raw.decode("utf-8").strip()
                if not line.startswith("data:"):
                    continue
                body = line[5:].strip()
                if body == "[DONE]":
                    finished = True
                    break
                data = json.loads(body)
                choices = data.get("choices") or []
                # Only the provider's final usage chunk (no choices) is a
                # trustworthy amount for billing an interrupted generation.
                if data.get("usage") is not None and not choices:
                    usage = usage_from(data)
                    with generation.lock:
                        generation.usage = usage
                    yield event("usage", usage)
                if choices:
                    delta = choices[0].get("delta") or {}
                    token = delta.get("content")
                    if isinstance(token, str) and token:
                        with generation.lock:
                            if len(generation.partial) + len(token) > 200_000:
                                raise ProviderError(502, "Provider reply is too long.")
                            generation.partial += token
                        yield event("token", {"text": token})
            if generation.cancelled.is_set():
                yield event("cancelled", {"usage": generation.usage,
                                          "partialOutput": generation.partial,
                                          "providerStarted": generation.provider_started})
                return
            if not finished or usage is None:
                raise ProviderError(502, "Provider did not finish with usage.")
            with generation.lock:
                generation.completed = True
            yield event("completed", {"requestId": request.request_id})
        except (ProviderError, OSError, TimeoutError, HttpClientError, ValueError, UnicodeError):
            if generation is not None and generation.cancelled.is_set():
                yield event("cancelled", {"usage": generation.usage,
                                          "partialOutput": generation.partial,
                                          "providerStarted": generation.provider_started})
            else:
                # ASP.NET retains the reservation when billing is uncertain.
                yield event("error", {"code": "PROVIDER_FAILURE",
                                      "message": "Provider reply could not be completed."})
        finally:
            if connection is not None:
                connection.close()
            if generation is not None:
                with _registry_lock:
                    if _active.get(request.request_id) is generation:
                        del _active[request.request_id]

    return StreamingResponse(generator(), media_type="text/event-stream",
                             headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"})
