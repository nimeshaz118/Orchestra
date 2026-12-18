"""Exercise the actual graph, private route and adapter without provider credentials."""
import json
import os
import unittest
from datetime import UTC, datetime, timedelta
from types import SimpleNamespace
from unittest.mock import patch

from fastapi.testclient import TestClient

from agent_demo import ACTION
from main import app, plan_signature
from orchestrator import MODEL
from provider_models import ProviderEndpoint, ProviderError, ProviderRejected, PublicHTTPSConnection
from week1_demo import fixture, post, uid


def reply(action, finish="stop"):
    return {"choices": [{"message": {"content": json.dumps(action), "reasoning_content": "internal-only"},
                         "finish_reason": finish}], "usage": {"prompt_tokens": 20, "completion_tokens": 10}}


class AgentTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, ORCHESTRA_AI_SERVICE_TOKEN="svc", ORCHESTRA_NEMOTRON_ENABLED="true"))
        self.enterContext(patch("provider_models.PublicHTTPSConnection", side_effect=AssertionError))
        self.enterContext(patch("planning.classify", side_effect=AssertionError("unexpected regex classification")))
        self.key = self.enterContext(patch("main.provider_key", return_value="sample"))
        self.remote = self.enterContext(patch("provider_models.ProviderEndpoint.request_json", return_value=reply(ACTION)))
        self.client = self.enterContext(TestClient(app))
        self.body = fixture("My login screen crashes") | {"intentMode": "nemotron"}

    def send(self):
        return post(self.client, self.body, "svc")

    def test_classifies_once_then_ranks_with_private_snapshot(self):
        self.body["recentHistory"] = [{"role": "assistant", "content": "older private text"},
                                      {"role": "user", "content": "I made a new website."},
                                      {"role": "assistant", "content": "Which page is failing?"}]
        response = self.send()
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers["X-Plan-Signature"],
                         plan_signature("svc", "decision", self.body["correlationId"], response.content))
        self.remote.assert_called_once()
        self.key.assert_called_once_with("NVIDIA_API_KEY")
        path, payload = self.remote.call_args.args
        self.assertEqual(path, "chat/completions")
        self.assertEqual(payload["model"], MODEL)
        self.assertTrue(payload["chat_template_kwargs"]["enable_thinking"])
        self.assertEqual(json.loads(payload["messages"][-1]["content"]),
                         {"message": self.body["message"], "recentHistory": self.body["recentHistory"][-2:]})
        self.assertNotIn(self.body["userId"], json.dumps(payload))
        self.assertNotIn("older private text", json.dumps(payload))
        self.assertNotIn("internal-only", response.text)
        decision = response.json()
        self.assertEqual(decision["profile"]["reason"], "NEMOTRON")
        self.assertEqual(decision["ranked"][0]["modelId"], uid(1))
        self.assertEqual(decision["fallbackModelIds"], [uid(2)])

    def test_general_intent_uses_general_priorities_and_skips_expensive_backup(self):
        self.remote.return_value = reply(ACTION | {"taskCategory": "GENERAL_PURPOSE"})
        decision = self.send().json()
        self.assertEqual([c["modelId"] for c in decision["ranked"]], [uid(2), uid(1)])
        self.assertEqual(decision["fallbackModelIds"], [])

    def test_no_backup_for_nonrepeatable_action(self):
        self.remote.return_value = reply(ACTION | {"retryable": False})
        result = self.send().json()
        self.assertEqual(len(result["ranked"]), 2)
        self.assertEqual(result["fallbackModelIds"], [])

    def test_ambiguous_prompt_requires_clarification(self):
        self.remote.return_value = reply(ACTION | {"needsClarification": True})
        response = self.send()
        self.assertEqual(response.status_code, 422)
        self.assertEqual(response.json()["error"], "NEEDS_CLARIFICATION")
        self.assertEqual(response.json()["ranked"], [])
        self.assertFalse(response.json()["profile"]["retryable"])

    def test_no_downgrade_on_invalid_action_or_interrupted_response(self):
        for bad in (reply(ACTION | {"modelId": uid(2)}), reply(ACTION | {"tool": "execute"}),
                    reply(ACTION | {"retryable": "true"}), reply(ACTION | {"taskCategory": "HACK"}),
                    reply(ACTION, "length"), reply(ACTION, "content_filter"), reply("broken"), {}):
            with self.subTest(reply=bad):
                self.remote.return_value = bad
                response = self.send()
                self.assertEqual(response.status_code, 503)
                self.assertNotIn("internal-only", response.text)

    def test_sanitized_provider_failure_no_reclassification(self):
        self.remote.side_effect = ProviderError(503, "private upstream data")
        response = self.send()
        self.assertEqual(response.status_code, 503)
        self.assertNotIn("private upstream data", response.text)
        self.remote.assert_called_once()

    def test_timeout_does_not_retry(self):
        self.remote.side_effect = TimeoutError
        self.assertEqual(self.send().status_code, 503)
        self.remote.assert_called_once()

    def test_expired_snapshot_and_disabled_mode_send_nothing(self):
        self.body = fixture(now=datetime.now(UTC)-timedelta(minutes=2)) | {"intentMode": "nemotron"}
        self.assertEqual(self.send().status_code, 409)
        self.body = fixture() | {"intentMode": "nemotron"}
        os.environ.pop("ORCHESTRA_NEMOTRON_ENABLED")
        self.assertEqual(self.send().status_code, 503)
        self.key.assert_not_called()
        self.remote.assert_not_called()

    def test_cannot_switch_to_nemotron_without_a_signature(self):
        response = self.client.post("/internal/v1/plan", json=self.body, headers={
            "Authorization": "Bearer svc", "X-Correlation-Id": self.body["correlationId"],
            "X-Plan-Signature": "forged"})
        self.assertEqual(response.status_code, 401)
        self.remote.assert_not_called()


class TransportTests(unittest.TestCase):
    def test_only_explicit_pre_generation_rejections_qualify(self):
        for code, reason in ((429, "RATE_LIMIT"), (401, "AUTH_REJECTED"), (404, "MODEL_UNAVAILABLE")):
            with self.assertRaises(ProviderRejected) as failure:
                ProviderEndpoint._check_status(SimpleNamespace(status=code))
            self.assertEqual(failure.exception.rejection, reason)
        for code in (400, 402, 403, 408, 500, 502, 503, 504):
            with self.assertRaises(ProviderError) as failure:
                ProviderEndpoint._check_status(SimpleNamespace(status=code))
            self.assertNotIsInstance(failure.exception, ProviderRejected)

    def test_failed_connection_is_distinct_from_post_send_timeout(self):
        with patch("provider_models.socket.getaddrinfo", side_effect=TimeoutError):
            with self.assertRaises(ProviderRejected) as failure:
                PublicHTTPSConnection("example.invalid", None, timeout=1).connect()
            self.assertEqual(failure.exception.rejection, "CONNECT_FAILED")
