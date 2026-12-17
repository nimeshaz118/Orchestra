"""Private chat proxy. Provider credentials stay inside the AI service."""
import json
import threading
from contextlib import closing
from time import monotonic
from typing import Literal

from fastapi import HTTPException
from fastapi.responses import StreamingResponse
from langchain_core.messages import convert_to_messages
from pydantic import BaseModel, Field

from provider_models import (
    ProviderCall,
    ProviderCancelled,
    ProviderChatAdapter,
    ProviderConnectionRequest,
    ProviderError,
)

MAX_PROVIDER_LINE = 256_000
PENDING_TTL_SECONDS = 120
_registry_lock = threading.Lock()
_active: dict[str, "ActiveGeneration"] = {}
_pending: dict[str, float] = {}


class ActiveGeneration:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.call = ProviderCall()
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
            generation.call.cancel()
            state = "cancellation_requested" if generation.call.started else "cancelled"
        result = {"requestId": request_id, "state": state,
                  "providerCancellationSupported": False,
                  "providerStarted": generation.call.started,
                  "partialOutput": generation.partial or None,
                  "usage": generation.usage}
    return result


def _register_generation(request_id: str) -> ActiveGeneration:
    with _registry_lock:
        _prune_pending()
        if request_id in _active:
            raise ProviderError(409, "Duplicate request ID.")
        generation = ActiveGeneration()
        if _pending.pop(request_id, None) is not None:
            generation.call.cancel()
        _active[request_id] = generation
        return generation


class ChatInputMessage(BaseModel):
    role: Literal["user", "assistant", "system"]
    content: str


class SelectedProvider(ProviderConnectionRequest):
    model_id: str = Field(alias="modelId")
    display_name: str = Field(alias="displayName")
    model_key: str = Field(alias="modelKey")


class PrivateChatRequest(BaseModel):
    request_id: str = Field(alias="requestId")
    messages: list[ChatInputMessage] = Field(min_length=1, max_length=13)
    candidate: SelectedProvider
    max_output_tokens: int = Field(alias="maxOutputTokens", ge=1, le=4096)


def adapter_for(request: PrivateChatRequest) -> ProviderChatAdapter:
    from main import registered_endpoint

    candidate = request.candidate
    return ProviderChatAdapter(registered_endpoint(candidate), candidate.model_key, request.max_output_tokens)


def nonstream_chat(request: PrivateChatRequest) -> dict:
    adapter = adapter_for(request)
    messages = convert_to_messages([item.model_dump() for item in request.messages])
    try:
        reply = adapter.complete(messages, require_string_content=True)
        if reply.usage is None:
            raise ProviderError(502, "Provider usage was not reported or is invalid.")
        return {"requestId": request.request_id, "modelId": request.candidate.model_id,
                "text": reply.text, "usage": reply.usage.model_dump(by_alias=True, exclude={"provider_usage_id"})}
    except ProviderError as error:
        raise HTTPException(error.status_code, str(error)) from None


def event(name: str, payload: dict) -> str:
    return f"event: {name}\ndata: {json.dumps(payload, separators=(',', ':'))}\n\n"


def stream_chat(request: PrivateChatRequest) -> StreamingResponse:
    adapter = adapter_for(request)
    messages = convert_to_messages([item.model_dump() for item in request.messages])

    def generator():
        generation = None
        try:
            generation = _register_generation(request.request_id)
            if generation.call.cancelled.is_set():
                raise ProviderCancelled
            with closing(adapter.stream(messages, generation.call, max_line_bytes=MAX_PROVIDER_LINE)) as chunks:
                for chunk in chunks:
                    if chunk.usage is not None:
                        usage = chunk.usage.model_dump(by_alias=True, exclude={"provider_usage_id"})
                        with generation.lock:
                            generation.usage = usage
                        yield event("usage", usage)
                    if chunk.text and not generation.call.cancelled.is_set():
                        with generation.lock:
                            if len(generation.partial) + len(chunk.text) > 200_000:
                                raise ProviderError(502, "Provider reply is too long.")
                            generation.partial += chunk.text
                        yield event("token", {"text": chunk.text})
            with generation.lock:
                if generation.call.cancelled.is_set():
                    raise ProviderCancelled
                if generation.usage is None:
                    raise ProviderError(502, "Provider did not finish with usage.")
                generation.completed = True
            yield event("completed", {"requestId": request.request_id})
        except (ProviderError, ProviderCancelled):
            if generation is not None and generation.call.cancelled.is_set():
                started = generation.call.started
                usage = generation.usage if started else {"inputTokens": 0, "outputTokens": 0}
                yield event("cancelled", {"usage": usage,
                                          "partialOutput": generation.partial,
                                          "providerStarted": started})
            else:
                # ASP.NET retains the reservation when billing is uncertain.
                yield event("error", {"code": "PROVIDER_FAILURE",
                                      "message": "Provider reply could not be completed."})
        finally:
            if generation is not None:
                with _registry_lock:
                    if _active.get(request.request_id) is generation:
                        del _active[request.request_id]

    return StreamingResponse(generator(), media_type="text/event-stream",
                             headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"})
