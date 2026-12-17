import json
import os
import unittest
from email.message import Message
from unittest.mock import MagicMock, patch

from fastapi.testclient import TestClient

from main import app
from chat import _active, _pending, _registry_lock, cancel_generation


class ChatTests(unittest.TestCase):
    def setUp(self):
        self.environment = patch.dict(os.environ, {
            "ORCHESTRA_AI_SERVICE_TOKEN": "internal-test-token",
            "CATALOG_API_KEY": "provider-test-token",
        })
        self.environment.start()
        self.addCleanup(self.environment.stop)
        self.mock_connection = self.enterContext(patch("provider_models.PublicHTTPSConnection"))
        self.response = MagicMock(status=200)
        self.response.__enter__.return_value = self.response
        self.response.headers = Message()
        self.response.headers["Content-Type"] = "text/event-stream"
        self.mock_connection.return_value.getresponse.return_value = self.response
        self.addCleanup(self.clear_registry)

    @staticmethod
    def clear_registry():
        with _registry_lock:
            _active.clear()
            _pending.clear()

    @staticmethod
    def body():
        return {
            "requestId": "f27e3e4e-47d6-4fbd-bd8e-90552fd8e50b",
            "messages": [{"role": "user", "content": "hello"}],
            "candidate": {
                "modelId": "191d17af-6955-4fcb-bef5-e843e00fa4e9",
                "displayName": "Example",
                "modelKey": "example/model",
                "baseUrl": "https://provider.example.test/v1",
                "credentialReference": "CATALOG_API_KEY",
                "timeoutSeconds": 5,
            },
            "maxOutputTokens": 16,
        }

    def test_chat_routes_require_service_token(self):
        with TestClient(app) as client:
            for path in ("/internal/v1/chat", "/internal/v1/chat/stream"):
                self.assertEqual(client.post(path, json=self.body()).status_code, 401)
        self.mock_connection.assert_not_called()

    def test_stream_propagates_tokens_and_usage_without_exposing_credential(self):
        self.response.readline.side_effect = [
            b'data: {"choices":[{"delta":{"content":"Hi"}}]}\n',
            b'\n',
            b'data: {"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2}}\n',
            b'\n',
            b'data: [DONE]\n',
            b'\n',
        ]
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat/stream", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 200)
        self.assertIn("event: token\ndata: {\"text\":\"Hi\"}", result.text)
        self.assertIn('"inputTokens":4,"outputTokens":2', result.text)
        self.assertIn("event: completed", result.text)
        self.assertNotIn("provider-test-token", result.text)
        sent = self.mock_connection.return_value.request.call_args
        payload = json.loads(sent.args[2])
        self.assertTrue(payload["stream"])
        self.assertEqual(payload["stream_options"], {"include_usage": True})

    def test_missing_provider_usage_ends_with_error_not_completed(self):
        self.response.readline.side_effect = [
            b'data: {"choices":[{"delta":{"content":"partial"}}]}\n',
            b'\n',
            b'data: [DONE]\n',
            b'\n',
        ]
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat/stream", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 200)
        self.assertIn("event: error", result.text)
        self.assertNotIn("event: completed", result.text)

    def test_nonstream_requires_usage(self):
        self.response.read.return_value = json.dumps({
            "choices": [{"message": {"content": "Hello"}}],
            "usage": {"prompt_tokens": 4, "completion_tokens": 2},
        }).encode()
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 200)
        self.assertEqual(result.json()["usage"], {"inputTokens": 4, "outputTokens": 2})

    def test_nonstream_rejects_non_text_provider_replies(self):
        self.response.read.return_value = json.dumps({
            "choices": [{"message": {"content": None}}],
            "usage": {"prompt_tokens": 4, "completion_tokens": 2},
        }).encode()
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 502)

    def test_cancel_route_requires_service_authentication_and_trace_id(self):
        path = f'/internal/v1/requests/{self.body()["requestId"]}/cancel'
        with TestClient(app) as client:
            self.assertEqual(client.post(path, json={"reason": "user_cancelled"}).status_code, 401)
            self.assertEqual(client.post(path, json={"reason": "user_cancelled"},
                                         headers={"Authorization": "Bearer internal-test-token"}).status_code, 422)
            result = client.post(path, json={"reason": "user_cancelled"}, headers={
                "Authorization": "Bearer internal-test-token",
                "X-Correlation-Id": "a2eed6db-1cb4-4921-bca2-a18f87d51583"})
        self.assertEqual(result.status_code, 200)
        self.assertEqual(result.json()["state"], "not_found")

    def test_cancel_before_registration_never_sends_prompt_to_provider(self):
        request_id = self.body()["requestId"]
        self.assertEqual(cancel_generation(request_id)["state"], "not_found")
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat/stream", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 200)
        self.assertIn("event: cancelled", result.text)
        self.assertIn('"providerStarted":false', result.text)
        self.assertIn('"inputTokens":0,"outputTokens":0', result.text)
        self.mock_connection.return_value.request.assert_not_called()

    def test_cancel_after_provider_started_without_usage_is_uncertain(self):
        request_id = self.body()["requestId"]

        def interrupted(_limit):
            outcome = cancel_generation(request_id)
            self.assertEqual(outcome["state"], "cancellation_requested")
            self.assertTrue(outcome["providerStarted"])
            raise OSError("Provider socket closed during cancellation")

        self.response.readline.side_effect = interrupted
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat/stream", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertIn("event: cancelled", result.text)
        self.assertIn('"usage":null', result.text)
        self.assertNotIn("event: completed", result.text)

    def test_cancel_with_final_provider_usage_preserves_usage(self):
        request_id = self.body()["requestId"]
        chunks = iter([
            b'data: {"choices":[{"delta":{"content":"Hi"}}]}\n',
            b'\n',
            b'data: {"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2}}\n',
            b'\n',
        ])

        def read_then_cancel(_limit):
            try:
                return next(chunks)
            except StopIteration:
                outcome = cancel_generation(request_id)
                self.assertEqual(outcome["usage"], {"inputTokens": 4, "outputTokens": 2})
                self.assertEqual(outcome["partialOutput"], "Hi")
                raise OSError("Provider socket closed during cancellation")

        self.response.readline.side_effect = read_then_cancel
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat/stream", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertIn('"inputTokens":4,"outputTokens":2', result.text)
        self.assertIn("event: cancelled", result.text)
        self.assertNotIn("event: completed", result.text)


if __name__ == "__main__":
    unittest.main()
