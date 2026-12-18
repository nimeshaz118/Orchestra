import json
import socket
import ssl
from contextlib import closing, suppress
from dataclasses import dataclass, field
from http.client import HTTPException as HttpClientError, HTTPResponse, HTTPSConnection
from ipaddress import IPv6Address, ip_address, ip_network
from threading import Event, Lock
from time import monotonic
from typing import Annotated, Any, Generator
from urllib.parse import SplitResult
from langchain_core.callbacks import CallbackManagerForLLMRun
from langchain_core.embeddings import Embeddings
from langchain_core.language_models.chat_models import BaseChatModel
from langchain_core.messages import AIMessage, BaseMessage, convert_to_openai_messages
from langchain_core.outputs import ChatGeneration, ChatResult
from pydantic import BaseModel, Field, PrivateAttr

MAX_RESPONSE_BYTES = 2 * 1024 * 1024
GLOBAL_IPV6_UNICAST = ip_network("2000::/3")


class ProviderConnectionRequest(BaseModel):
    base_url: str = Field(alias="baseUrl")
    credential_reference: str | None = Field(alias="credentialReference")
    timeout_seconds: int = Field(alias="timeoutSeconds", ge=1, le=600)


class ProviderError(Exception):
    def __init__(self, status_code: int, message: str):
        super().__init__(message)
        self.status_code = status_code

    @property
    def category(self) -> str:
        return {422: "PROVIDER_CONFIGURATION_INVALID", 503: "PROVIDER_UNAVAILABLE",
                504: "PROVIDER_TIMEOUT"}.get(self.status_code, "PROVIDER_RESPONSE_ERROR")


class ProviderRejected(ProviderError):
    """Definitive rejection at connection setup or before a successful response."""

    def __init__(self, category: str, status_code: int):
        super().__init__(status_code, "The provider rejected the call before generation.")
        self.rejection = category


class ProviderCancelled(Exception):
    pass


class ProviderCall:
    def __init__(self):
        self.cancelled = Event()
        self._lock = Lock()
        self._connection: PublicHTTPSConnection | None = None
        self._started = False

    @property
    def started(self) -> bool:
        with self._lock:
            return self._started

    def attach(self, connection: "PublicHTTPSConnection") -> None:
        with self._lock:
            if self.cancelled.is_set():
                raise ProviderCancelled
            self._started = True
            self._connection = connection

    def detach(self) -> None:
        with self._lock:
            self._connection = None

    def cancel(self) -> None:
        with self._lock:
            if self.cancelled.is_set():
                return
            self.cancelled.set()
            if self._connection is not None:
                self._connection.interrupt()


class PublicHTTPSConnection(HTTPSConnection):
    def __init__(self, host: str, port: int | None, *, timeout: int):
        self.tls_context = ssl.create_default_context()
        self._interrupted = Event()
        self._transport: socket.socket | None = None
        super().__init__(host, self.default_port if port is None else port, timeout=timeout, context=self.tls_context)

    def interrupt(self) -> None:
        self._interrupted.set()
        transport = self._transport
        if transport is not None:
            with suppress(OSError):
                transport.shutdown(socket.SHUT_RDWR)

    def connect(self) -> None:
        try:
            self._connect_before_send()
        except OSError:
            # No HTTP request bytes can have been sent until connect() returns.
            raise ProviderRejected("CONNECT_FAILED", 503) from None

    def _connect_before_send(self) -> None:
        if self._interrupted.is_set():
            raise ProviderCancelled
        deadline = monotonic() + self.timeout
        addresses = socket.getaddrinfo(self.host, self.port, type=socket.SOCK_STREAM)
        if not addresses or any(not is_public_address(address[4][0]) for address in addresses):
            raise ProviderError(422, "Provider endpoints must resolve to public IP addresses.")

        # Connect to a checked address without a second DNS lookup. TLS still verifies the saved hostname.
        last_error = None
        for family, sock_type, protocol, _, address in addresses:
            remaining = deadline - monotonic()
            if remaining <= 0:
                raise TimeoutError("The provider connection timed out.")
            connection = socket.socket(family, sock_type, protocol)
            transport = self._transport = connection
            connection.settimeout(remaining)
            try:
                if self._interrupted.is_set():
                    raise ProviderCancelled
                connection.connect(address)
                transport = self.tls_context.wrap_socket(connection, server_hostname=self.host,
                                                         do_handshake_on_connect=False)
                self._transport = transport
                if self._interrupted.is_set():
                    raise ProviderCancelled
                transport.do_handshake()
                self.sock = transport
            except ProviderCancelled:
                transport.close()
                raise
            except OSError as error:
                transport.close()
                if self._interrupted.is_set():
                    raise ProviderCancelled from None
                last_error = error
            else:
                return
        raise last_error or OSError("The provider connection could not be opened.")


def is_public_address(value: str) -> bool:
    address = ip_address(value)
    if isinstance(address, IPv6Address) and address not in GLOBAL_IPV6_UNICAST:
        return False
    return address.is_global and not address.is_multicast and not address.is_reserved


@dataclass(frozen=True)
class ProviderEndpoint:
    address: SplitResult
    timeout_seconds: int
    api_key: str | None = field(repr=False)

    def _headers(self, accept: str, has_payload: bool) -> dict[str, str]:
        headers = {"Accept": accept}
        if self.api_key is not None:
            headers["Authorization"] = f"Bearer {self.api_key}"
        if has_payload:
            headers["Content-Type"] = "application/json"
        return headers

    @staticmethod
    def _check_status(response: HTTPResponse) -> None:
        if response.status == 429:
            raise ProviderRejected("RATE_LIMIT", 503)
        if response.status == 401:
            raise ProviderRejected("AUTH_REJECTED", 502)
        if response.status == 404:
            raise ProviderRejected("MODEL_UNAVAILABLE", 502)
        if response.status in (408, 504):
            raise ProviderError(504, "The provider timed out.")
        if response.status >= 500:
            raise ProviderError(503, "The provider is unavailable.")
        if response.status != 200:
            raise ProviderError(502, "The provider rejected the request.")

    def request_json(self, path: str, payload: dict[str, Any] | None = None, *,
                     call: ProviderCall | None = None) -> dict[str, Any]:
        connection = PublicHTTPSConnection(self.address.hostname, self.address.port, timeout=self.timeout_seconds)
        try:
            if call is not None:
                call.attach(connection)
            connection.request("GET" if payload is None else "POST", f"{self.address.path}/{path}",
                               None if payload is None else json.dumps(payload),
                               self._headers("application/json", payload is not None))
            with connection.getresponse() as response:
                self._check_status(response)
                raw = response.read(MAX_RESPONSE_BYTES + 1)

            if len(raw) > MAX_RESPONSE_BYTES:
                raise ValueError("Response exceeds the size limit.")
            result = json.loads(raw)
            if not isinstance(result, dict):
                raise ValueError("Expected a JSON object.")
            return result
        except TimeoutError:
            raise ProviderError(504, "The provider timed out.") from None
        except (OSError, HttpClientError):
            raise ProviderError(503, "The provider is unavailable.") from None
        except ValueError:
            raise ProviderError(502, "The provider returned an invalid response.") from None
        finally:
            connection.close()
            if call is not None:
                call.detach()

    def stream_json(self, path: str, payload: dict[str, Any], call: ProviderCall, *,
                    max_line_bytes: int = MAX_RESPONSE_BYTES) -> Generator[dict[str, Any], None, None]:
        connection = PublicHTTPSConnection(self.address.hostname, self.address.port, timeout=self.timeout_seconds)
        total_bytes = 0
        deadline = monotonic() + self.timeout_seconds
        try:
            call.attach(connection)
            connection.request("POST", f"{self.address.path}/{path}", json.dumps(payload),
                               self._headers("text/event-stream", True))
            with connection.getresponse() as response:
                self._check_status(response)
                if response.headers.get_content_type() != "text/event-stream":
                    raise ValueError("Expected an event stream.")
                data_lines = []
                while not call.cancelled.is_set():
                    if monotonic() >= deadline:
                        raise TimeoutError
                    line = response.readline(max_line_bytes + 1)
                    if not line:
                        raise ValueError("The stream ended before its completion event.")
                    if len(line) > max_line_bytes:
                        raise ValueError("The stream event exceeded the line size limit.")
                    total_bytes += len(line)
                    if total_bytes > MAX_RESPONSE_BYTES:
                        raise ValueError("The stream exceeded the response size limit.")
                    line = line.rstrip(b"\r\n")
                    if line.startswith(b"data:"):
                        data_lines.append(line[5:].removeprefix(b" "))
                    elif not line and data_lines:
                        data = b"\n".join(data_lines)
                        data_lines.clear()
                        if data.strip() == b"[DONE]":
                            return
                        chunk = json.loads(data)
                        if not isinstance(chunk, dict) or chunk.get("error") is not None:
                            raise ValueError("The provider returned an invalid event.")
                        yield chunk
                raise ProviderCancelled
        except TimeoutError:
            raise ProviderError(504, "The provider timed out.") from None
        except (OSError, HttpClientError):
            raise ProviderError(503, "The provider is unavailable.") from None
        except ValueError:
            raise ProviderError(502, "The provider returned an invalid stream.") from None
        finally:
            connection.close()
            call.detach()


TokenCount = Annotated[int, Field(strict=True, ge=0)]


class ProviderUsage(BaseModel):
    input_tokens: TokenCount = Field(serialization_alias="inputTokens")
    output_tokens: TokenCount = Field(serialization_alias="outputTokens")
    provider_usage_id: str | None = Field(serialization_alias="providerUsageId")


@dataclass(frozen=True)
class ProviderChatResult:
    text: str
    response_id: str | None
    finish_reason: str | None
    usage: ProviderUsage | None


def read_usage(raw: object, response_id: str | None) -> ProviderUsage | None:
    if raw is None:
        return None
    if not isinstance(raw, dict):
        raise ProviderError(502, "The provider returned malformed usage.")
    input_tokens = raw.get("prompt_tokens")
    output_tokens = raw.get("completion_tokens")
    if type(input_tokens) is not int or type(output_tokens) is not int or not (
            0 <= input_tokens <= 2_147_483_647 and 0 <= output_tokens <= 2_147_483_647):
        raise ProviderError(502, "The provider returned malformed usage.")
    return ProviderUsage(input_tokens=input_tokens, output_tokens=output_tokens, provider_usage_id=response_id)


def finish_reason(raw: object) -> str | None:
    if raw is None:
        return None
    if isinstance(raw, str):
        if raw in ("stop", "length", "content_filter", "tool_calls", "function_call"):
            return raw
        if raw == "max_tokens":
            return "length"
        if raw == "end_turn":
            return "stop"
    return "other"


@dataclass(frozen=True)
class ProviderChatAdapter:
    endpoint: ProviderEndpoint
    model: str
    max_output_tokens: int
    enable_thinking: bool | None = None

    def payload(self, messages: list[BaseMessage], *, stream: bool) -> dict:
        payload = chat_payload(self.model, messages, self.max_output_tokens, stream=stream)
        if self.enable_thinking is not None:
            payload["chat_template_kwargs"] = {"enable_thinking": self.enable_thinking}
        if stream:
            payload["stream_options"] = {"include_usage": True}
        return payload

    def response_id(self, raw: object) -> str | None:
        if (isinstance(raw, str) and 0 < len(raw) <= 200 and raw.isprintable()
                and (not self.endpoint.api_key or self.endpoint.api_key not in raw)):
            return raw
        return None

    def complete(self, messages: list[BaseMessage], call: ProviderCall | None = None, *,
                 require_string_content: bool = False, reasoning_budget: int | None = None) -> ProviderChatResult:
        payload = self.payload(messages, stream=False)
        if reasoning_budget is not None:
            payload.update(reasoning_budget=reasoning_budget, temperature=0.1)
        data = self.endpoint.request_json("chat/completions", payload, call=call)
        choices = data.get("choices")
        if not isinstance(choices, list) or not choices or not isinstance(choices[0], dict):
            raise ProviderError(502, "The provider returned an invalid chat response.")
        message = choices[0].get("message")
        if not isinstance(message, dict):
            raise ProviderError(502, "The provider returned an invalid chat response.")
        content = message.get("content")
        if require_string_content and not isinstance(content, str):
            raise ProviderError(502, "The provider returned an invalid chat response.")
        try:
            text = AIMessage(content="" if content is None else content).text
        except ValueError:
            raise ProviderError(502, "The provider returned an invalid chat response.") from None
        response_id = self.response_id(data.get("id"))
        return ProviderChatResult(text, response_id, finish_reason(choices[0].get("finish_reason")),
                                  read_usage(data.get("usage"), response_id))

    def stream(self, messages: list[BaseMessage], call: ProviderCall, *,
               max_line_bytes: int = MAX_RESPONSE_BYTES) -> Generator[ProviderChatResult, None, None]:
        payload = self.payload(messages, stream=True)
        response_id = None
        with closing(self.endpoint.stream_json("chat/completions", payload, call,
                                               max_line_bytes=max_line_bytes)) as chunks:
            for chunk in chunks:
                response_id = self.response_id(chunk.get("id")) or response_id
                choices = chunk.get("choices")
                if choices == [] or (choices is None and isinstance(chunk.get("usage"), dict)):
                    yield ProviderChatResult("", response_id, None, read_usage(chunk.get("usage"), response_id))
                    continue
                if not isinstance(choices, list) or not choices or not isinstance(choices[0], dict):
                    raise ProviderError(502, "The provider returned an invalid event.")
                delta = choices[0].get("delta", {})
                if not isinstance(delta, dict) or (delta.get("content") is not None
                                                   and not isinstance(delta["content"], str)):
                    raise ProviderError(502, "The provider returned an invalid event.")
                reason = finish_reason(choices[0].get("finish_reason"))
                usage = read_usage(chunk.get("usage"), response_id) if reason is not None else None
                yield ProviderChatResult(delta.get("content") or "", response_id, reason, usage)


class ProviderChatModel(BaseChatModel):
    model: str
    max_output_tokens: int
    _endpoint: ProviderEndpoint = PrivateAttr()
    _call: ProviderCall | None = PrivateAttr(default=None)

    def __init__(self, endpoint: ProviderEndpoint, model: str, max_output_tokens: int,
                 call: ProviderCall | None = None):
        super().__init__(model=model, max_output_tokens=max_output_tokens, cache=False)
        self._endpoint = endpoint
        self._call = call

    @property
    def _llm_type(self) -> str:
        return "orchestra-provider-chat"

    def _generate(
        self,
        messages: list[BaseMessage],
        stop: list[str] | None = None,
        run_manager: CallbackManagerForLLMRun | None = None,
        **kwargs: Any,
    ) -> ChatResult:
        payload = chat_payload(self.model, messages, self.max_output_tokens, stream=False)
        if stop:
            payload["stop"] = stop
        response = self._endpoint.request_json("chat/completions", payload, call=self._call)
        choices = response.get("choices")
        if not isinstance(choices, list) or not choices or not isinstance(choices[0], dict):
            raise ProviderError(502, "The provider returned an invalid chat response.")
        message = choices[0].get("message")
        if not isinstance(message, dict):
            raise ProviderError(502, "The provider returned an invalid chat response.")
        content = message.get("content")
        try:
            reply = AIMessage(
                content="" if content is None else content,
                response_metadata={"provider_usage": response.get("usage"), "provider_response_id": response.get("id"),
                                   "finish_reason": choices[0].get("finish_reason")},
            )
        except ValueError:
            raise ProviderError(502, "The provider returned an invalid chat response.") from None
        return ChatResult(generations=[ChatGeneration(message=reply)])


def chat_payload(model: str, messages: list[BaseMessage], max_output_tokens: int, *,
                 stream: bool) -> dict[str, Any]:
    return {
        "model": model,
        "messages": convert_to_openai_messages(messages),
        "max_tokens": max_output_tokens,
        "stream": stream,
    }


class ProviderEmbeddings(Embeddings):
    def __init__(self, endpoint: ProviderEndpoint, model: str, adapter: str):
        self._endpoint = endpoint
        self._model = model
        self._adapter = adapter

    def embed_query(self, text: str) -> list[float]:
        return self._embed([text], "query")[0]

    def embed_documents(self, texts: list[str]) -> list[list[float]]:
        return self._embed(texts, "passage") if texts else []

    def _embed(self, texts: list[str], input_type: str) -> list[list[float]]:
        payload: dict[str, Any] = {"model": self._model, "input": texts}
        if self._adapter == "nvidia":
            payload["input_type"] = input_type

        data = self._endpoint.request_json("embeddings", payload).get("data")
        if not isinstance(data, list) or len(data) != len(texts):
            raise ProviderError(502, "The provider returned invalid embeddings.")

        embeddings = []
        for item in data:
            vector = item.get("embedding") if isinstance(item, dict) else None
            if not isinstance(vector, list) or not vector or not all(type(value) in (int, float) for value in vector):
                raise ProviderError(502, "The provider returned invalid embeddings.")
            embeddings.append(vector)
        return embeddings
