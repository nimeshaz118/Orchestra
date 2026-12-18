import asyncio
import json
from collections import OrderedDict
from contextlib import aclosing
from dataclasses import dataclass, field
from time import monotonic
from typing import Annotated, AsyncGenerator, Callable, Generator, Literal
from uuid import UUID

from fastapi import HTTPException, Response
from fastapi.responses import StreamingResponse
from langchain_core.messages import AIMessage, BaseMessage, HumanMessage
from pydantic import BaseModel, ConfigDict, Field, field_validator

from provider_models import (
    ProviderCall,
    ProviderCancelled,
    ProviderChatModel,
    ProviderConnectionRequest,
    ProviderEndpoint,
    ProviderError,
    chat_payload,
)

CancellationReason = Literal["user_cancelled", "client_disconnected", "timeout", "administrative"]
CompletionStatus = Literal["completed", "partial", "cancelled", "outcome_uncertain"]
RequestState = Literal["cancellation_requested", "cancelled", "completed", "not_found"]
TokenCount = Annotated[int, Field(strict=True, ge=0)]


class ChatHistoryEntry(BaseModel):
    role: Literal["user", "assistant"]
    content: str = Field(min_length=1, max_length=20_000)


class ModelCandidate(BaseModel):
    model_id: UUID = Field(alias="modelId")
    provider_id: UUID = Field(alias="providerId")
    context_limit: int | None = Field(default=None, alias="contextLimit", gt=0)
    capabilities: dict[str, object] | list[str] = Field(default_factory=dict)
    credit_rates: dict[str, object] = Field(default_factory=dict, alias="creditRates")

    def supports(self, capability: str) -> bool:
        if isinstance(self.capabilities, list):
            return capability in self.capabilities
        return self.capabilities.get(capability) is True


class RoutingPolicy(BaseModel):
    model_config = ConfigDict(extra="forbid")

    policy_id: UUID | None = Field(default=None, alias="policyId")
    policy_version: int | str | None = Field(default=None, alias="policyVersion")
    preferred_model_ids: list[UUID] = Field(default_factory=list, alias="preferredModelIds", max_length=32)
    allow_fallback: bool = Field(default=True, alias="allowFallback", strict=True)


class ServiceRestrictions(BaseModel):
    model_config = ConfigDict(extra="forbid")

    department_id: UUID | None = Field(default=None, alias="departmentId")
    allowed_provider_ids: list[UUID] | None = Field(default=None, alias="allowedProviderIds", max_length=32)
    required_capabilities: list[str] = Field(default_factory=list, alias="requiredCapabilities", max_length=32)
    max_input_tokens: int | None = Field(default=None, alias="maxInputTokens", gt=0, strict=True)
    max_output_tokens: int | None = Field(default=None, alias="maxOutputTokens", gt=0, strict=True)


class ChatRequest(BaseModel):
    request_id: UUID = Field(alias="requestId")
    user_id: UUID = Field(alias="userId")
    conversation_id: UUID = Field(alias="conversationId")
    message: str = Field(min_length=1, max_length=20_000)
    history: list[ChatHistoryEntry] = Field(default_factory=list, alias="recentHistory", max_length=24)
    candidates: list[ModelCandidate] = Field(alias="permittedModelCandidates", max_length=32)
    routing_policy: RoutingPolicy = Field(alias="routingPolicy")
    service_restrictions: ServiceRestrictions = Field(alias="serviceRestrictions")
    max_output_tokens: int = Field(alias="maxOutputTokens", strict=True, gt=0)

    @field_validator("message")
    @classmethod
    def message_must_contain_text(cls, value: str) -> str:
        if not value.strip():
            raise ValueError("Supply a message containing text.")
        return value

    @field_validator("candidates")
    @classmethod
    def candidate_ids_must_be_unique(cls, value: list[ModelCandidate]) -> list[ModelCandidate]:
        if len({candidate.model_id for candidate in value}) != len(value):
            raise ValueError("Model candidates must have unique IDs.")
        return value


class ChatCatalogModel(ProviderConnectionRequest):
    model_id: UUID = Field(alias="modelId")
    provider_id: UUID = Field(alias="providerId")
    provider_model_key: str = Field(alias="providerModelKey", min_length=1, max_length=200)
    context_window_tokens: int | None = Field(alias="contextWindowTokens", gt=0)


class ProviderUsage(BaseModel):
    input_tokens: TokenCount = Field(serialization_alias="inputTokens")
    output_tokens: TokenCount = Field(serialization_alias="outputTokens")
    provider_usage_id: str | None = Field(serialization_alias="providerUsageId")


class ChatResponse(BaseModel):
    request_id: UUID = Field(serialization_alias="requestId")
    answer: str
    selected_model_id: UUID | None = Field(serialization_alias="selectedModelId")
    selected_provider_id: UUID | None = Field(serialization_alias="selectedProviderId")
    usage: ProviderUsage | None
    completion_status: CompletionStatus = Field(serialization_alias="completionStatus")
    safe_error_category: str | None = Field(serialization_alias="safeErrorCategory")


class CancelChatRequest(BaseModel):
    reason: CancellationReason


class CancelChatResponse(BaseModel):
    request_id: UUID = Field(serialization_alias="requestId")
    state: RequestState
    provider_cancellation_supported: Literal[False] = Field(default=False,
                                                           serialization_alias="providerCancellationSupported")
    partial_output: str | None = Field(default=None, serialization_alias="partialOutput")
    usage: ProviderUsage | None = None
    provider_started: bool | None = Field(default=None, serialization_alias="providerStarted")


@dataclass
class Generation:
    request_id: UUID
    call: ProviderCall = field(default_factory=ProviderCall)
    cancel_reason: CancellationReason | None = None
    text: list[str] = field(default_factory=list)
    usage: ProviderUsage | None = None
    provider_request_id: str | None = None

    def cancel(self, reason: CancellationReason) -> None:
        if self.cancel_reason is None:
            self.cancel_reason = reason
            self.call.cancel()

    def cancellation_result(self, state: RequestState) -> CancelChatResponse:
        return CancelChatResponse(request_id=self.request_id, state=state,
                                  partial_output="".join(self.text) or None, usage=self.usage,
                                  provider_started=self.call.started)


class Generations:
    # Keep recently finished IDs to make repeated cancellation and submission predictable.
    retention_seconds = 15 * 60
    max_finished = 2048
    max_active = 128
    max_retained_text = 4 * 1024 * 1024
    pending_seconds = 120
    max_pending = 1024

    def __init__(self):
        self.active: dict[UUID, Generation] = {}
        self.finished: OrderedDict[UUID, tuple[float, CancelChatResponse]] = OrderedDict()
        self.pending: OrderedDict[UUID, tuple[float, CancellationReason]] = OrderedDict()
        self.retained_text = 0

    def start(self, request_id: UUID) -> Generation:
        self.prune()
        if request_id in self.active or request_id in self.finished:
            raise HTTPException(409, "This request ID has already been submitted.")
        if len(self.active) >= self.max_active:
            raise HTTPException(503, "The AI service is busy.")
        generation = Generation(request_id)
        pending = self.pending.pop(request_id, None)
        if pending is not None:
            generation.cancel(pending[1])
        self.active[request_id] = generation
        return generation

    def finish(self, generation: Generation) -> None:
        if self.active.get(generation.request_id) is not generation:
            return
        del self.active[generation.request_id]
        result = (generation.cancellation_result("cancelled") if generation.cancel_reason else
                  CancelChatResponse(request_id=generation.request_id, state="completed"))
        self.finished[generation.request_id] = (monotonic(), result)
        self.retained_text += len(result.partial_output or "")
        self.prune()

    def cancel(self, request_id: UUID, reason: CancellationReason) -> CancelChatResponse:
        self.prune()
        generation = self.active.get(request_id)
        if generation is not None:
            generation.cancel(reason)
            return generation.cancellation_result("cancellation_requested")
        if request_id in self.finished:
            return self.finished[request_id][1]
        # Cancellation can reach Python just before the stream request is registered.
        self.pending[request_id] = (monotonic(), reason)
        self.pending.move_to_end(request_id)
        self.prune()
        return CancelChatResponse(request_id=request_id, state="not_found")

    def prune(self) -> None:
        now = monotonic()
        while self.pending:
            oldest, _ = next(iter(self.pending.values()))
            if oldest > now - self.pending_seconds and len(self.pending) <= self.max_pending:
                break
            self.pending.popitem(last=False)

        expires_before = now - self.retention_seconds
        while self.finished:
            oldest, _ = next(iter(self.finished.values()))
            if (oldest > expires_before and len(self.finished) <= self.max_finished and
                    self.retained_text <= self.max_retained_text):
                break
            _, (_, result) = self.finished.popitem(last=False)
            self.retained_text -= len(result.partial_output or "")


@dataclass(frozen=True)
class SelectedChat:
    model: ChatCatalogModel
    endpoint: ProviderEndpoint
    messages: list[BaseMessage]
    max_output_tokens: int


def select_chat(request: ChatRequest, catalog: list[ChatCatalogModel],
                endpoint_for: Callable[[ChatCatalogModel], ProviderEndpoint]) -> SelectedChat:
    messages: list[BaseMessage] = [
        HumanMessage(entry.content) if entry.role == "user" else AIMessage(entry.content)
        for entry in request.history
    ]
    messages.append(HumanMessage(request.message))
    # A conservative input-size estimate for models without a tokenizer in this service.
    estimated_input = sum(len(message.content.encode("utf-8", errors="surrogatepass")) + 8 for message in messages) + 16
    restrictions = request.service_restrictions
    output_limit = min(request.max_output_tokens, restrictions.max_output_tokens or request.max_output_tokens)
    if restrictions.max_input_tokens is not None and estimated_input > restrictions.max_input_tokens:
        raise HTTPException(422, "The conversation exceeds the configured input limit.")

    available = {model.model_id: model for model in catalog}
    preferred = {model_id: index for index, model_id in enumerate(request.routing_policy.preferred_model_ids)}
    candidates = sorted(request.candidates, key=lambda item: preferred.get(item.model_id, len(preferred)))
    invalid_provider_configuration = False
    for candidate in candidates:
        model = available.get(candidate.model_id)
        if model is None or model.provider_id != candidate.provider_id:
            continue
        if restrictions.allowed_provider_ids is not None and model.provider_id not in restrictions.allowed_provider_ids:
            continue
        if not all(candidate.supports(capability) for capability in restrictions.required_capabilities):
            continue
        limits = [limit for limit in (candidate.context_limit, model.context_window_tokens) if limit is not None]
        if limits and estimated_input + output_limit > min(limits):
            continue
        try:
            endpoint = endpoint_for(model)
        except HTTPException:
            invalid_provider_configuration = True
            if not request.routing_policy.allow_fallback:
                break
        else:
            return SelectedChat(model, endpoint, messages, output_limit)
    if invalid_provider_configuration:
        raise HTTPException(503, "The approved provider configuration is unavailable.")
    raise HTTPException(422, "No permitted chat model meets the request restrictions.")


def read_usage(raw: object, reference: object) -> ProviderUsage | None:
    if not isinstance(raw, dict):
        return None
    input_tokens = raw.get("prompt_tokens")
    output_tokens = raw.get("completion_tokens")
    if type(input_tokens) is not int or type(output_tokens) is not int or min(input_tokens, output_tokens) < 0:
        return None
    usage_id = reference if isinstance(reference, str) and 0 < len(reference) <= 200 else None
    return ProviderUsage(input_tokens=input_tokens, output_tokens=output_tokens, provider_usage_id=usage_id)


def error_category(error: ProviderError) -> str:
    return {422: "PROVIDER_CONFIGURATION_INVALID", 502: "PROVIDER_RESPONSE_ERROR", 503: "PROVIDER_UNAVAILABLE",
            504: "PROVIDER_TIMEOUT"}.get(error.status_code, "PROVIDER_RESPONSE_ERROR")


def completion_with_usage(usage: ProviderUsage | None, finish_reason: object) -> CompletionStatus:
    if usage is None:
        return "outcome_uncertain"
    return "partial" if finish_reason in ("length", "content_filter") else "completed"


async def complete_chat(generation: Generation, chat: SelectedChat | None, response: Response) -> ChatResponse:
    category = None
    status: CompletionStatus = "cancelled"
    if chat is not None and not generation.cancel_reason:
        model = ProviderChatModel(chat.endpoint, chat.model.provider_model_key, chat.max_output_tokens, generation.call)
        try:
            reply = await asyncio.wait_for(asyncio.to_thread(model.invoke, chat.messages), chat.endpoint.timeout_seconds)
            generation.text.append(reply.text)
            generation.usage = read_usage(reply.response_metadata.get("provider_usage"),
                                          reply.response_metadata.get("provider_response_id"))
            status = completion_with_usage(generation.usage, reply.response_metadata.get("finish_reason"))
            category = None if generation.usage else "PROVIDER_USAGE_UNAVAILABLE"
        except ProviderCancelled:
            pass
        except TimeoutError:
            generation.call.cancel()
            response.status_code = 504
            status, category = "outcome_uncertain", "PROVIDER_TIMEOUT"
        except ProviderError as error:
            response.status_code = error.status_code
            status, category = "outcome_uncertain", error_category(error)
        except asyncio.CancelledError:
            generation.cancel("client_disconnected")
            raise
    if generation.cancel_reason:
        response.status_code = 200
        status, category = "cancelled", None
    return ChatResponse(request_id=generation.request_id, answer="".join(generation.text),
                        selected_model_id=chat.model.model_id if chat else None,
                        selected_provider_id=chat.model.provider_id if chat else None,
                        usage=generation.usage, completion_status=status, safe_error_category=category)


def format_event(name: str, payload: dict) -> str:
    return f"event: {name}\ndata: {json.dumps(payload, separators=(',', ':'))}\n\n"


def stream_choice(chunk: dict) -> tuple[str, object]:
    choices = chunk.get("choices")
    if choices == []:
        return "", None
    if not isinstance(choices, list) or not isinstance(choices[0], dict):
        raise ProviderError(502, "The provider returned an invalid event.")
    delta = choices[0].get("delta", {})
    if not isinstance(delta, dict) or (delta.get("content") is not None and not isinstance(delta["content"], str)):
        raise ProviderError(502, "The provider returned an invalid event.")
    return delta.get("content") or "", choices[0].get("finish_reason")


def close_reader(task: asyncio.Task, chunks: Generator[dict, None, None]) -> None:
    if not task.cancelled():
        task.exception()
    chunks.close()


async def stream_chat(registry: Generations, generation: Generation,
                      chat: SelectedChat | None) -> AsyncGenerator[str, None]:
    chunks = None
    reader = None
    terminal = False
    try:
        if chat is not None and not generation.cancel_reason:
            chunk_model = str(chat.model.model_id)
            yield format_event("model", {"modelId": chunk_model, "providerId": str(chat.model.provider_id)})
            payload = chat_payload(chat.model.provider_model_key, chat.messages, chat.max_output_tokens, stream=True)
            payload["stream_options"] = {"include_usage": True}
            chunks = chat.endpoint.stream_json("chat/completions", payload, generation.call)
            reference = None
            failure = None
            finish_reason = None
            loop = asyncio.get_running_loop()
            deadline = loop.time() + chat.endpoint.timeout_seconds
            try:
                while not generation.cancel_reason:
                    reader = asyncio.create_task(asyncio.to_thread(next, chunks, None))
                    chunk = await asyncio.wait_for(asyncio.shield(reader), deadline - loop.time())
                    if chunk is None:
                        break
                    reference = chunk.get("id") or reference
                    if isinstance(reference, str) and 0 < len(reference) <= 255:
                        generation.provider_request_id = reference
                    usage = read_usage(chunk.get("usage"), reference)
                    if usage is not None:
                        generation.usage = usage
                    if generation.cancel_reason:
                        break
                    text, reason = stream_choice(chunk)
                    if reason is not None:
                        finish_reason = reason
                    if text:
                        generation.text.append(text)
                        yield format_event("token", {"text": text})
            except ProviderCancelled:
                pass
            except TimeoutError:
                generation.call.cancel()
                failure = "PROVIDER_TIMEOUT"
            except ProviderError as error:
                failure = error_category(error)

            if not generation.cancel_reason:
                if generation.usage is not None:
                    yield format_event("usage", generation.usage.model_dump(by_alias=True))
                if not generation.cancel_reason:
                    terminal = True
                    registry.finish(generation)
                    if failure is not None:
                        payload = {"safeErrorCategory": failure, "partialOutput": "".join(generation.text)}
                        if generation.provider_request_id is not None:
                            payload["providerRequestId"] = generation.provider_request_id
                        yield format_event("error", payload)
                    else:
                        status = completion_with_usage(generation.usage, finish_reason)
                        payload = {"status": status}
                        if generation.provider_request_id is not None and generation.usage is None:
                            payload["providerRequestId"] = generation.provider_request_id
                        yield format_event("completed", payload)
        if not terminal and generation.cancel_reason:
            terminal = True
            result = generation.cancellation_result("cancelled")
            registry.finish(generation)
            payload = {"partialOutput": result.partial_output,
                       "usage": result.usage.model_dump(by_alias=True) if result.usage else None,
                       "providerStarted": result.provider_started}
            if generation.provider_request_id is not None:
                payload["providerRequestId"] = generation.provider_request_id
            yield format_event("cancelled", payload)
    finally:
        if not terminal:
            generation.cancel("client_disconnected")
        if chunks is not None:
            if reader is None:
                chunks.close()
            elif not reader.done():
                reader.add_done_callback(lambda task: close_reader(task, chunks))
            else:
                close_reader(reader, chunks)
        registry.finish(generation)


class ChatStreamResponse(StreamingResponse):
    async def stream_response(self, send) -> None:
        async with aclosing(self.body_iterator):
            await super().stream_response(send)
