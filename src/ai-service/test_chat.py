"""Real signature checks on the two execution routes and their compatibility aliases."""
import json
import os
import unittest
from datetime import UTC, datetime, timedelta
from unittest.mock import patch
from uuid import uuid4

from fastapi.testclient import TestClient

from chat import signature
from main import app


def envelope(body, stream, correlation):
    return body | {
        "schemaVersion": "v1", "publicRequestId": body["requestId"], "attemptId": str(uuid4()),
        "correlationId": correlation, "attemptNumber": 1, "pricingId": str(uuid4()), "pricingVersion": 1,
        "expiresAt": (datetime.now(UTC) + timedelta(seconds=59)).isoformat(), "stream": stream,
        "routingPolicy": {"policyId": str(uuid4()), "policyVersion": "a"*64, "allowFallback": False},
        "serviceRestrictions": body["serviceRestrictions"] | {"maxInputTokens": 32000}}


def send(client, path, body, headers, *, signed=None):
    raw = json.dumps(body).encode()
    approved = raw if signed is None else json.dumps(signed).encode()
    mac = signature("svc-token", headers["X-Correlation-Id"], approved)
    return client.post(path, content=raw, headers=headers | {"X-Execution-Signature": mac,
                                                            "Content-Type": "application/json"})


class AuthorizationTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, ORCHESTRA_AI_SERVICE_TOKEN="svc-token"))
        self.upstream = self.enterContext(patch("provider_models.PublicHTTPSConnection", side_effect=AssertionError))
        self.catalog = self.enterContext(patch("main.request_catalog"))
        self.client = self.enterContext(TestClient(app))
        self.trace = str(uuid4())
        self.headers = {"Authorization": "Bearer svc-token", "X-Correlation-Id": self.trace}
        self.body = envelope({
            "requestId": str(uuid4()), "userId": str(uuid4()), "conversationId": str(uuid4()),
            "message": "sensitive input", "recentHistory": [], "maxOutputTokens": 100,
            "permittedModelCandidates": [dict(modelId=str(uuid4()), providerId=str(uuid4()), contextLimit=8192)],
            "serviceRestrictions": {}}, False, self.trace)

    def tearDown(self):
        self.upstream.assert_not_called()

    def test_unsigned_and_legacy_direct_provider_payloads_are_denied(self):
        for path in ("/internal/chat", "/internal/chat/stream", "/internal/v1/chat", "/internal/v1/chat/stream"):
            self.assertEqual(self.client.post(path, json=self.body).status_code, 401)
            for payload in (self.body, {"candidate": {"baseUrl": "https://example.invalid"}}):
                self.assertEqual(self.client.post(path, json=payload, headers=self.headers).status_code, 401)
        self.catalog.assert_not_called()

    def test_every_bound_field_is_authenticated(self):
        for key, value in (("pricingVersion", 2), ("message", "changed"), ("attemptId", str(uuid4())),
                           ("maxOutputTokens", 4000), ("recentHistory", [dict(role="user", content="changed")]),
                           ("routingPolicy", {}), ("permittedModelCandidates", [])):
            reply = send(self.client, "/internal/chat", self.body | {key: value}, self.headers, signed=self.body)
            self.assertEqual(reply.status_code, 401)
        self.catalog.assert_not_called()

    def test_mode_trace_expiry_and_shape_are_checked_before_redemption(self):
        for change in ({"stream": True}, {"expiresAt": datetime.now(UTC).isoformat()}, {"pricingVersion": 0},
                       {"permittedModelCandidates": []}, {"correlationId": str(uuid4())},
                       {"publicRequestId": str(uuid4())}, {"model": "override"}):
            reply = send(self.client, "/internal/chat", self.body | change, self.headers)
            self.assertEqual(reply.status_code, 422)
            self.assertNotIn("sensitive input", reply.text)
        self.catalog.assert_not_called()

    def test_approval_requires_committed_reservation_even_on_alias(self):
        self.catalog.return_value = None
        for path in ("/internal/chat", "/internal/chat/stream", "/internal/v1/chat", "/internal/v1/chat/stream"):
            reply = send(self.client, path, self.body | {"stream": path.endswith("/stream")}, self.headers)
            self.assertEqual(reply.status_code, 503)
            self.assertEqual(reply.headers["X-Orchestra-Provider-Started"], "false")
            self.assertEqual(self.catalog.call_args.args[1], "/internal/v1/chat/claim")
            self.assertNotIn("sensitive input", str(self.catalog.call_args))
