import json
import os
import unittest
from unittest.mock import MagicMock, patch

from fastapi.testclient import TestClient

from main import app


class ChatTests(unittest.TestCase):
    def setUp(self):
        self.environment = patch.dict(os.environ, {
            "ORCHESTRA_AI_SERVICE_TOKEN": "internal-test-token",
            "CATALOG_API_KEY": "provider-test-token",
        })
        self.environment.start()
        self.addCleanup(self.environment.stop)
        self.connection = patch("chat.PublicHTTPSConnection")
        self.mock_connection = self.connection.start()
        self.addCleanup(self.connection.stop)
        provider_connection = patch("provider_models.PublicHTTPSConnection", self.mock_connection)
        provider_connection.start()
        self.addCleanup(provider_connection.stop)
        self.response = MagicMock(status=200)
        self.mock_connection.return_value.getresponse.return_value = self.response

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
            b'data: {"choices":[],"usage":{"prompt_tokens":4,"completion_tokens":2}}\n',
            b'data: [DONE]\n',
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
            b'data: [DONE]\n',
        ]
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat/stream", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 200)
        self.assertIn("event: error", result.text)
        self.assertNotIn("event: completed", result.text)

    def test_nonstream_requires_usage(self):
        self.response.__enter__.return_value = self.response
        self.response.read.return_value = json.dumps({
            "choices": [{"message": {"content": "Hello"}}],
            "usage": {"prompt_tokens": 4, "completion_tokens": 2},
        }).encode()
        with TestClient(app) as client:
            result = client.post("/internal/v1/chat", json=self.body(),
                                 headers={"Authorization": "Bearer internal-test-token"})
        self.assertEqual(result.status_code, 200)
        self.assertEqual(result.json()["usage"], {"inputTokens": 4, "outputTokens": 2})


if __name__ == "__main__":
    unittest.main()
