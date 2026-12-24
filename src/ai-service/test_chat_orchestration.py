import asyncio
import json
import os
import unittest
from concurrent.futures import ThreadPoolExecutor
from email.message import Message
from threading import Event
from unittest.mock import MagicMock, patch
from uuid import uuid4

from fastapi import HTTPException
from fastapi.testclient import TestClient

from chat_orchestration import ChatCatalogModel, ChatRequest, ChatStreamResponse, Generations, select_chat, stream_chat
from test_chat import envelope, send
from main import app, load_chat_models, registered_endpoint


HEADERS = {"Authorization": "Bearer svc-token", "X-Correlation-Id": str(uuid4())}


class PrivateChatTests(unittest.TestCase):
    def setUp(self):
        environment = patch.dict(os.environ, {"ORCHESTRA_AI_SERVICE_TOKEN": "svc-token"})
        environment.start()
        self.addCleanup(environment.stop)
        registry = patch("main.generations", Generations())
        registry.start()
        self.addCleanup(registry.stop)
        self.client = self.enterContext(TestClient(app))
        self.request_id, self.model, self.provider = [str(uuid4()) for _ in range(3)]
        self.body = {
            "requestId": self.request_id, "userId": str(uuid4()), "conversationId": str(uuid4()),
            "message": "What is next?", "recentHistory": [{"role": "user", "content": "Hi"}],
            "permittedModelCandidates": [{"modelId": self.model, "providerId": self.provider, "contextLimit": 4096}],
            "routingPolicy": {}, "serviceRestrictions": {"maxOutputTokens": 24}, "maxOutputTokens": 32,
        }
        self.catalog_payload = {
            "modelId": self.model, "providerId": self.provider, "contextWindowTokens": 4096,
            "providerModelKey": "provider/chat-v1", "baseUrl": "https://provider.example.test/v1",
            "credentialReference": None, "timeoutSeconds": 5,
        }
        self.catalog = self.enterContext(patch("main.load_chat_models",
                                               return_value=[ChatCatalogModel.model_validate(self.catalog_payload)]))
        self.connection = self.enterContext(patch("provider_models.PublicHTTPSConnection"))
        self.provider_reply = MagicMock(status=200)
        self.provider_reply.__enter__.return_value = self.provider_reply
        self.connection.return_value.getresponse.return_value = self.provider_reply
        self.provider_reply.headers = Message()
        self.provider_reply.headers["Content-Type"] = "text/event-stream"

    def chat(self, path="/internal/chat", *, headers=HEADERS):
        return send(self.client, path, envelope(self.body, path.endswith("/stream"), headers["X-Correlation-Id"]), headers)

    def cancel(self, request_id=None):
        return self.client.post(f"/internal/requests/{request_id or self.request_id}/cancel",
                                json={"reason": "user_cancelled"}, headers=HEADERS)

    def set_lines(self, *lines):
        self.provider_reply.readline.side_effect = [
            b"data: " + json.dumps(line).encode() + b"\n" if isinstance(line, dict) else line for line in lines
        ]

    def test_authorization_and_correlation_are_required(self):
        for path, payload in (
            ("/internal/chat", self.body), ("/internal/chat/stream", self.body),
            (f"/internal/requests/{self.request_id}/cancel", {"reason": "administrative"}),
        ):
            unauthenticated = self.client.post(path, json=payload, headers={"X-Correlation-Id": str(uuid4())})
            self.assertEqual(unauthenticated.status_code, 401)
            invalid = self.client.post(path, json=payload, headers=HEADERS | {"Authorization": "Bearer invalid"})
            self.assertEqual(invalid.status_code, 401)
            no_trace = self.client.post(path, json=payload, headers={"Authorization": HEADERS["Authorization"]})
            self.assertEqual(no_trace.status_code, 422)
        self.catalog.assert_not_called()
        self.connection.assert_not_called()

    def test_complete_chat_returns_usage_and_rejects_duplicate_request(self):
        self.provider_reply.read.return_value = (
            b'{"id":"response-1","choices":[{"message":{"content":"Next step."},"finish_reason":"stop"}],'
            b'"usage":{"prompt_tokens":7,"completion_tokens":3}}'
        )
        response = self.chat()
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers["X-Correlation-Id"], HEADERS["X-Correlation-Id"])
        result = response.json()
        self.assertGreaterEqual(result.pop("providerLatencyMs"), 0)
        self.assertEqual(result, {
            "requestId": self.request_id, "answer": "Next step.", "providerStarted": True,
            "selectedModelId": self.model, "selectedProviderId": self.provider,
            "usage": {"inputTokens": 7, "outputTokens": 3, "providerUsageId": "response-1"},
            "completionStatus": "completed", "safeErrorCategory": None,
            "providerResponseId": "response-1", "finishReason": "stop",
        })
        method, path, sent, _ = self.connection.return_value.request.call_args.args
        self.assertEqual((method, path), ("POST", "/v1/chat/completions"))
        self.assertEqual(json.loads(sent), {
            "model": "provider/chat-v1", "messages": [{"role": "user", "content": "Hi"},
                                                     {"role": "user", "content": "What is next?"}],
            "max_tokens": 24, "stream": False,
        })
        self.assertEqual(self.chat("/internal/chat/stream").status_code, 409)
        self.assertEqual(self.cancel().json()["state"], "completed")
        self.assertEqual(self.cancel(str(uuid4())).json()["state"], "not_found")

    def test_catalog_look_up_passes_only_requested_model_ids_to_dotnet(self):
        self.catalog.side_effect = load_chat_models
        with patch.dict(os.environ, {"ORCHESTRA_API_BASE_URL": "http://localhost:5000"}), \
                patch("main.HTTPConnection") as bridge:
            bridge_response = bridge.return_value.getresponse.return_value.__enter__.return_value
            bridge_response.status = 200
            bridge_response.read.return_value = json.dumps([self.catalog_payload]).encode()
            self.provider_reply.read.return_value = b'{"choices":[{"message":{"content":"Hi"}}]}'
            response = self.chat()
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.json()["completionStatus"], "outcome_uncertain")
            bridge.return_value.request.assert_called_once()
            self.assertEqual(bridge.return_value.request.call_args.args, ("POST", "/internal/v1/chat/claim"))
            payload = json.loads(bridge.return_value.request.call_args.kwargs["body"])
            self.assertEqual(set(payload), {"requestId", "executionId", "attemptId", "digest"})
            self.assertEqual(payload["executionId"], self.request_id)
            self.assertEqual(len(payload["digest"]), 64)

    def test_chat_filters_mismatched_provider_and_preserves_uncertain_timeout(self):
        allowed_provider = self.body["permittedModelCandidates"][0]["providerId"]
        self.body["permittedModelCandidates"][0]["providerId"] = str(uuid4())
        self.assertEqual(self.chat().status_code, 422)
        self.connection.assert_not_called()
        self.body["permittedModelCandidates"][0]["providerId"] = allowed_provider
        self.provider_reply.status = 504
        response = self.chat()
        self.assertEqual(response.status_code, 504)
        self.assertEqual(response.json()["completionStatus"], "outcome_uncertain")
        self.assertEqual(response.json()["safeErrorCategory"], "PROVIDER_TIMEOUT")
        self.assertIsNone(response.json()["usage"])

    def test_stream_normalizes_model_tokens_usage_and_completion(self):
        self.set_lines({"id": "response-1", "choices": [{"delta": {"content": "Hello"}}]}, b"\n",
                       {"choices": [{"delta": {}, "finish_reason": "stop"}]}, b"\n",
                       {"choices": [], "usage": {"prompt_tokens": 2, "completion_tokens": 1}}, b"\n",
                       b"data: [DONE]\n", b"\n")
        response = self.chat("/internal/chat/stream")
        self.assertEqual(response.status_code, 200)
        self.assertTrue(response.headers["Content-Type"].startswith("text/event-stream"))
        self.assertEqual([line for line in response.text.splitlines() if line.startswith("event:")],
                         ["event: model", "event: token", "event: usage", "event: completed"])
        self.assertIn('data: {"inputTokens":2,"outputTokens":1,"providerUsageId":"response-1"}', response.text)
        completion = json.loads(response.text.split("event: completed\ndata: ")[1].splitlines()[0])
        self.assertGreaterEqual(completion.pop("providerLatencyMs"), 0)
        self.assertEqual(completion, {"status": "completed", "providerResponseId": "response-1",
                                      "finishReason": "stop"})

    def test_nvidia_and_openai_compatible_options_share_the_chat_contract(self):
        for host, reference, final_chunk in (
            ("nvidia.example.test", "NVIDIA_TEST_API_KEY", {"choices": []}),
            ("compatible.example.test", "COMPATIBLE_TEST_API_KEY", {}),
        ):
            with self.subTest(provider=host), patch.dict(os.environ, {reference: "mock-provider-key"}):
                model, provider = str(uuid4()), str(uuid4())
                self.body["permittedModelCandidates"] = [{"modelId": model, "providerId": provider, "contextLimit": 4096}]
                self.catalog.return_value = [ChatCatalogModel.model_validate(self.catalog_payload | {
                    "baseUrl": f"https://{host}/v1", "credentialReference": reference,
                    "modelId": model, "providerId": provider,
                })]
                usage = {"prompt_tokens": 5, "completion_tokens": 1}
                self.provider_reply.read.return_value = json.dumps({
                    "id": "provider-full-id", "usage": usage,
                    "choices": [{"message": {"content": "OK"}, "finish_reason": "stop"}],
                }).encode()
                self.body["requestId"] = str(uuid4())
                full = self.chat()
                self.assertEqual(full.status_code, 200)
                self.assertEqual(full.json()["providerResponseId"], "provider-full-id")
                self.assertEqual(full.json()["finishReason"], "stop")
                self.assertEqual(full.json()["usage"]["inputTokens"], 5)
                self.assertNotIn("mock-provider-key", full.text)

                self.body["requestId"] = str(uuid4())
                self.set_lines(b": provider keepalive\n", b"\n",
                               {"id": "provider-stream-id", "choices": [{"delta": {"content": "OK"}}]}, b"\n",
                               {"choices": [{"delta": {}, "finish_reason": "stop"}]}, b"\n",
                               final_chunk | {"usage": usage}, b"\n", b"data: [DONE]\n", b"\n")
                stream = self.chat("/internal/chat/stream")
                self.assertEqual(stream.status_code, 200)
                self.assertIn('"text":"OK"', stream.text)
                self.assertIn('"providerResponseId":"provider-stream-id"', stream.text)
                self.assertIn('"inputTokens":5,"outputTokens":1', stream.text)
                self.assertIn('"finishReason":"stop"', stream.text)
                self.assertNotIn("mock-provider-key", stream.text)
                self.assertEqual(self.connection.call_args.args[0], host)
                sent = self.connection.return_value.request.call_args.args
                self.assertEqual(sent[3]["Authorization"], "Bearer mock-provider-key")
                self.assertNotIn("mock-provider-key", sent[2])

    def test_missing_usage_and_malformed_usage_have_distinct_outcomes(self):
        for raw, expected, category in [(None, 200, "PROVIDER_USAGE_UNAVAILABLE"),
                                        ({"prompt_tokens": True, "completion_tokens": 3}, 502, "PROVIDER_RESPONSE_ERROR"),
                                        ({"prompt_tokens": -1, "completion_tokens": 3}, 502, "PROVIDER_RESPONSE_ERROR")]:
            self.body["requestId"] = str(uuid4())
            self.provider_reply.read.return_value = json.dumps({
                "choices": [{"message": {"content": "OK"}}], "usage": raw}).encode()
            response = self.chat()
            self.assertEqual(response.status_code, expected)
            self.assertEqual(response.json()["safeErrorCategory"], category)
            self.assertIsNone(response.json()["usage"])

    def test_conflicting_stream_usage_has_one_error_and_no_debit_evidence(self):
        self.set_lines({"choices": [], "usage": {"prompt_tokens": 2, "completion_tokens": 1}}, b"\n",
                       {"choices": [], "usage": {"prompt_tokens": 2, "completion_tokens": 5}}, b"\n")
        response = self.chat("/internal/chat/stream")
        self.assertEqual(response.text.count("event: error"), 1)
        self.assertNotIn("event: usage", response.text)
        self.assertNotIn("event: completed", response.text)

    def test_stream_with_only_interim_usage_keeps_billing_uncertain(self):
        self.set_lines({"id": "partial-usage", "choices": [{"delta": {"content": "OK"}}],
                        "usage": {"prompt_tokens": 3, "completion_tokens": 0}}, b"\n",
                       {"choices": [{"delta": {}, "finish_reason": "max_tokens"}]}, b"\n",
                       b"data: [DONE]\n", b"\n")
        response = self.chat("/internal/chat/stream")
        self.assertIn('"status":"outcome_uncertain"', response.text)
        self.assertIn("event: error", response.text)
        self.assertNotIn("event: completed", response.text)
        self.assertIn('"providerResponseId":"partial-usage"', response.text)
        self.assertIn('"finishReason":"length"', response.text)
        self.assertNotIn("event: usage", response.text)

    def test_disconnect_closes_reader_and_frees_registry(self):
        registry = Generations()
        request = ChatRequest.model_validate(self.body)
        chat = select_chat(request, self.catalog.return_value, registered_endpoint)
        generation = registry.start(request.request_id)
        self.set_lines({"choices": [{"delta": {"content": "partial"}}]}, b"\n")

        async def disconnect():
            stream = stream_chat(registry, generation, chat)
            self.assertTrue((await anext(stream)).startswith("event: model"))
            self.assertTrue((await anext(stream)).startswith("event: token"))
            await stream.aclose()

        asyncio.run(disconnect())
        self.connection.return_value.close.assert_called_once()
        self.assertEqual(registry.active, {})
        self.assertEqual(registry.cancel(request.request_id, "user_cancelled").state, "cancelled")

    def test_python_cannot_switch_without_another_approval(self):
        self.body["permittedModelCandidates"].append({"modelId": str(uuid4()), "providerId": self.provider})
        self.assertEqual(self.chat("/internal/chat/stream").status_code, 422)
        self.catalog.assert_not_called()
        self.connection.assert_not_called()

    def test_rejected_models_confirm_no_provider_started(self):
        self.catalog.return_value = []
        response = self.chat("/internal/chat/stream")
        self.assertEqual(response.status_code, 422)
        self.assertEqual(response.headers["X-Orchestra-Provider-Started"], "false")
        self.connection.assert_not_called()

    def test_nonstream_pre_generation_rate_limit_is_safe_and_terminal(self):
        self.provider_reply.status = 429
        result = self.chat()
        self.assertEqual(result.status_code, 503)
        self.assertEqual(result.headers["X-Orchestra-Provider-Started"], "false")
        self.assertEqual(result.headers["X-Orchestra-Rejection"], "RATE_LIMIT")
        self.assertEqual(self.chat().status_code, 409)
        self.connection.assert_called_once()

    def test_truncated_provider_data_never_becomes_completion(self):
        self.set_lines(b'data: {"sensitive":"raw-secret",broken}\n', b'\n')
        response = self.chat("/internal/chat/stream")
        self.assertEqual(response.text.count("event: error"), 1)
        self.assertNotIn("raw-secret", response.text)
        self.assertNotIn("event: completed", response.text)
        self.assertNotIn("event: rejected", response.text)
        self.assertEqual(self.cancel().json()["state"], "completed")

    def test_usage_preserved_on_cancel_after_last_tokens(self):
        self.set_lines({"choices": [{"delta": {"content": "A"}}]}, b"\n",
                       {"choices": [], "usage": {"prompt_tokens": 4, "completion_tokens": 1}}, b"\n")
        lines = self.provider_reply.readline.side_effect

        def read_line(_):
            line = next(lines, None)
            if line is not None:
                return line
            self.cancel()
            raise OSError

        self.provider_reply.readline.side_effect = read_line
        response = self.chat("/internal/chat/stream")
        self.assertIn('"inputTokens":4,"outputTokens":1', response.text)
        self.assertEqual(response.text.count("event: cancelled"), 1)
        self.assertNotIn("event: completed", response.text)

    def test_cancel_before_registration_prevents_a_provider_request(self):
        self.assertEqual(self.cancel().json()["state"], "not_found")
        response = self.chat("/internal/chat/stream")
        self.assertEqual(response.status_code, 200)
        self.assertIn('event: cancelled\ndata: {"partialOutput":null,"usage":null,"providerStarted":false}', response.text)
        self.assertFalse(self.cancel().json()["providerStarted"])
        self.catalog.assert_not_called()
        self.connection.assert_not_called()

    def test_partial_stream_failure_preserves_output_without_using_backup(self):
        self.set_lines({"choices": [{"delta": {"content": "Partial"}}]}, b"\n", b"")
        response = self.chat("/internal/chat/stream")
        error = json.loads(response.text.split("event: error\ndata: ")[1].splitlines()[0])
        self.assertEqual(error["safeErrorCategory"], "PROVIDER_RESPONSE_ERROR")
        self.assertEqual(error["partialOutput"], "Partial")
        self.connection.assert_called_once()

    def test_active_stream_can_be_cancelled_repeatedly_and_keeps_partial_output(self):
        reading, stopped = Event(), Event()
        first_event = iter([b'data: {"choices":[{"delta":{"content":"Partial"}}]}\n', b"\n"])

        def read_line(_):
            line = next(first_event, None)
            if line:
                return line
            reading.set()
            if not stopped.wait(3):
                raise TimeoutError
            raise OSError

        self.provider_reply.readline.side_effect = read_line
        self.connection.return_value.interrupt.side_effect = stopped.set
        with ThreadPoolExecutor(max_workers=1) as requests:
            stream = requests.submit(self.chat, "/internal/chat/stream")
            self.assertTrue(reading.wait(3))
            self.assertEqual(self.chat().status_code, 409)
            cancellation = self.cancel().json()
            self.assertEqual(cancellation["state"], "cancellation_requested")
            self.assertEqual(cancellation["partialOutput"], "Partial")
            self.assertFalse(cancellation["providerCancellationSupported"])
            self.assertTrue(cancellation["providerStarted"])
            self.assertIn('event: cancelled\ndata: {"partialOutput":"Partial","usage":null,"providerStarted":true}',
                          stream.result(4).text)
        output = stream.result().text
        self.assertEqual(output.count("event: cancelled"), 1)
        self.assertNotIn("event: completed", output)
        self.assertNotIn("event: error", output)
        repeat = self.cancel().json()
        self.assertEqual(repeat["state"], "cancelled")
        self.assertEqual(repeat["partialOutput"], "Partial")
        self.connection.return_value.interrupt.assert_called_once()

    def test_cancel_also_interrupts_a_nonstreaming_request(self):
        reading, stopped = Event(), Event()

        def read_reply(_):
            reading.set()
            if not stopped.wait(3):
                raise TimeoutError
            raise OSError

        self.provider_reply.read.side_effect = read_reply
        self.connection.return_value.interrupt.side_effect = stopped.set
        with ThreadPoolExecutor(max_workers=1) as requests:
            reply = requests.submit(self.chat)
            self.assertTrue(reading.wait(3))
            self.assertEqual(self.cancel().json()["state"], "cancellation_requested")
            response = reply.result(4)
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json()["completionStatus"], "cancelled")
        self.assertIsNone(response.json()["usage"])
        self.assertEqual(self.cancel().json()["state"], "cancelled")


class RegistryTests(unittest.IsolatedAsyncioTestCase):
    async def test_disconnect_during_headers_releases_active_slot(self):
        registry = Generations()
        generation = registry.start(uuid4())

        async def disconnect(_):
            raise OSError("closed")

        with self.assertRaises(OSError):
            await ChatStreamResponse(registry, generation, None).stream_response(disconnect)
        self.assertFalse(registry.active)
        self.assertEqual(generation.cancel_reason, "client_disconnected")
        self.assertEqual(registry.cancel(generation.request_id, "user_cancelled").state, "cancelled")

    async def test_active_pending_and_completed_registries_are_bounded(self):
        registry = Generations()
        registry.max_active = registry.max_pending = registry.max_finished = 1
        first = registry.start(uuid4())
        with self.assertRaises(HTTPException) as error:
            registry.start(uuid4())
        self.assertEqual(error.exception.status_code, 503)
        registry.finish(first)
        registry.cancel(uuid4(), "timeout")
        last = uuid4()
        registry.cancel(last, "administrative")
        self.assertEqual(list(registry.pending), [last])
        generation = registry.start(last)
        self.assertEqual(generation.cancel_reason, "administrative")
        registry.finish(generation)
        self.assertEqual(list(registry.finished), [last])
        self.assertFalse(registry.active)
