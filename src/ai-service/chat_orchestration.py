import asyncio
import json
from collections import OrderedDict
from contextlib import aclosing
from dataclasses import dataclass, field
from time import monotonic
from typing import AsyncGenerator, Callable, Generator, Literal
from uuid import UUID

from fastapi import HTTPException, Response
from fastapi.responses import StreamingResponse
from langchain_core.messages import AIMessage, BaseMessage, HumanMessage
from pydantic import BaseModel, ConfigDict, Field, field_validator

from provider_models import (
    ProviderCall,
    ProviderCancelled,
    ProviderChatAdapter,
    ProviderChatResult,
    ProviderConnectionRequest,
    ProviderEndpoint,
    ProviderError,
    ProviderRejected,
    ProviderUsage,
)

CancellationReason = Literal["user_cancelled", "client_disconnected", "timeout", "administrative"]
CompletionStatus = Literal["completed", "partial", "cancelled", "outcome_uncertain"]
RequestState = Literal["cancellation_requested", "cancelled", "completed", "not_found"]


class ChatHistoryEntry(BaseModel):
    model_config = ConfigDict(extra="forbid")
    role: Literal["user", "assistant"]
    content: str = Field(min_length=1, max_length=20_000)


class ModelCandidate(BaseModel):
    model_config = ConfigDict(extra="forbid")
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
    model_config = ConfigDict(extra="forbid")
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


class ChatResponse(BaseModel):
    request_id: UUID = Field(serialization_alias="requestId")
    answer: str
    selected_model_id: UUID | None = Field(serialization_alias="selectedModelId")
    selected_provider_id: UUID | None = Field(serialization_alias="selectedProviderId")
    usage: ProviderUsage | None
    completion_status: CompletionStatus = Field(serialization_alias="completionStatus")
    safe_error_category: str | None = Field(serialization_alias="safeErrorCategory")
    provider_started: bool = Field(serialization_alias="providerStarted")
    provider_response_id: str | None = Field(serialization_alias="providerResponseId")
    provider_latency_ms: int | None = Field(serialization_alias="providerLatencyMs")
    finish_reason: str | None = Field(serialization_alias="finishReason")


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

    def adapter(self) -> ProviderChatAdapter:
        # Reserve the bounded answer budget for visible text on our approved NVIDIA reasoning model.
        direct = (self.endpoint.address.hostname == "integrate.api.nvidia.com" and
                  self.model.provider_model_key == "nvidia/nemotron-3.5-lightning-30b-a3b")
        return ProviderChatAdapter(self.endpoint, self.model.provider_model_key, self.max_output_tokens,
                                   enable_thinking=False if direct else None)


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
        raise HTTPException(503, "The approved provider configuration is unavailable.",
                            headers={"X-Orchestra-Rejection": "PROVIDER_CONFIGURATION"})
    raise HTTPException(422, "No permitted chat model meets the request restrictions.")


def completion_with_usage(usage: ProviderUsage | None, finish_reason: str | None) -> CompletionStatus:
    if usage is None:
        return "outcome_uncertain"
    return "partial" if finish_reason in ("length", "content_filter") else "completed"


async def complete_chat(generation: Generation, chat: SelectedChat | None, response: Response) -> ChatResponse:
    category = None
    status: CompletionStatus = "cancelled"
    reply = None
    latency_ms = None
    if chat is not None and not generation.cancel_reason:
        adapter = chat.adapter()
        started = monotonic()
        try:
            reply = await asyncio.wait_for(asyncio.to_thread(adapter.complete, chat.messages, generation.call,
                                                             require_string_content=True),
                                           chat.endpoint.timeout_seconds)
            if len(reply.text) > 200_000:
                raise ProviderError(502, "Provider response too large.")
            generation.text.append(reply.text)
            generation.usage = reply.usage
            status = completion_with_usage(generation.usage, reply.finish_reason)
            category = None if generation.usage else "PROVIDER_USAGE_UNAVAILABLE"
        except ProviderCancelled:
            pass
        except TimeoutError:
            generation.call.cancel()
            response.status_code = 504
            status, category = "outcome_uncertain", "PROVIDER_TIMEOUT"
        except ProviderRejected as error:
            raise HTTPException(503, "The provider rejected the request.", headers={
                "X-Orchestra-Provider-Started": "false", "X-Orchestra-Rejection": error.rejection}) from None
        except ProviderError as error:
            response.status_code = error.status_code
            status, category = "outcome_uncertain", error.category
        except asyncio.CancelledError:
            generation.cancel("client_disconnected")
            raise
        finally:
            if generation.call.started:
                latency_ms = round((monotonic() - started) * 1000)
    if generation.cancel_reason:
        response.status_code = 200
        status, category = "cancelled", None
    return ChatResponse(request_id=generation.request_id, provider_started=generation.call.started, answer="".join(generation.text),
                        selected_model_id=chat.model.model_id if chat else None,
                        selected_provider_id=chat.model.provider_id if chat else None,
                        usage=generation.usage, completion_status=status, safe_error_category=category,
                        provider_response_id=reply.response_id if reply else None, provider_latency_ms=latency_ms,
                        finish_reason=reply.finish_reason if reply else None)


def format_event(name: str, payload: dict) -> str:
    return f"event: {name}\ndata: {json.dumps(payload, separators=(',', ':'))}\n\n"


def close_reader(task: asyncio.Task, chunks: Generator[ProviderChatResult, None, None]) -> None:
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
            adapter = chat.adapter()
            chunks = adapter.stream(chat.messages, generation.call)
            response_id = None
            failure = None
            rejection = None
            text_length = 0
            finish_reason = None
            loop = asyncio.get_running_loop()
            started = loop.time()
            deadline = started + chat.endpoint.timeout_seconds
            try:
                while not generation.cancel_reason:
                    reader = asyncio.create_task(asyncio.to_thread(next, chunks, None))
                    chunk = await asyncio.wait_for(asyncio.shield(reader), deadline - loop.time())
                    if chunk is None:
                        break
                    response_id = chunk.response_id
                    if generation.usage is not None and (chunk.text or (
                            chunk.usage is not None and chunk.usage != generation.usage)):
                        generation.usage = None
                        raise ProviderError(502, "Inconsistent provider usage.")
                    if chunk.usage is not None:
                        generation.usage = chunk.usage
                    if generation.cancel_reason:
                        break
                    if chunk.finish_reason is not None:
                        finish_reason = chunk.finish_reason
                    if chunk.text:
                        text_length += len(chunk.text)
                        if text_length > 200_000:
                            raise ProviderError(502, "Provider response too large.")
                        generation.text.append(chunk.text)
                        yield format_event("token", {"text": chunk.text})
            except ProviderCancelled:
                pass
            except TimeoutError:
                generation.call.cancel()
                failure = "PROVIDER_TIMEOUT"
            except ProviderRejected as error:
                if not generation.text and generation.usage is None and response_id is None and finish_reason is None:
                    rejection = error.rejection
                else:
                    failure = "PROVIDER_RESPONSE_ERROR"
            except ProviderError as error:
                failure = error.category

            if not generation.cancel_reason:
                if generation.usage is not None:
                    yield format_event("usage", generation.usage.model_dump(by_alias=True))
                if not generation.cancel_reason:
                    terminal = True
                    registry.finish(generation)
                    metadata = {"providerResponseId": response_id, "finishReason": finish_reason,
                                "providerLatencyMs": round((loop.time() - started) * 1000)}
                    if rejection is not None:
                        # This stream is over. Only .NET can authorize another model and hold.
                        yield format_event("rejected", {"reason": rejection, "executionId": str(generation.request_id),
                                                        "modelId": chunk_model, "generationStarted": False})
                    elif failure is not None:
                        yield format_event("error", {"safeErrorCategory": failure,
                                                     "partialOutput": "".join(generation.text), **metadata})
                    else:
                        status = completion_with_usage(generation.usage, finish_reason)
                        if generation.usage is None:
                            yield format_event("error", {"status": status, "safeErrorCategory": "PROVIDER_USAGE_UNAVAILABLE",
                                                         "partialOutput": "".join(generation.text), **metadata})
                        else:
                            yield format_event("completed", {"status": status, **metadata})
        if not terminal and generation.cancel_reason:
            terminal = True
            result = generation.cancellation_result("cancelled")
            registry.finish(generation)
            yield format_event("cancelled", {"partialOutput": result.partial_output,
                                             "usage": result.usage.model_dump(by_alias=True) if result.usage else None,
                                             "providerStarted": result.provider_started})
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
    def __init__(self, registry: Generations, generation: Generation, chat: SelectedChat | None, **kwargs):
        self.registry = registry
        self.generation = generation
        super().__init__(stream_chat(registry, generation, chat), **kwargs)

    async def stream_response(self, send) -> None:
        try:
            async with aclosing(self.body_iterator):
                await super().stream_response(send)
        finally:
            # A disconnect while sending response headers occurs before the generator's first iteration.
            if self.registry.active.get(self.generation.request_id) is self.generation:
                self.generation.cancel("client_disconnected")
                self.registry.finish(self.generation)
