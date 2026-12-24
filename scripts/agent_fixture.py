"""Loopback-only integration fixture for scripts/week1.py. Never used by the application."""
import io
import json
import os
from email.message import Message
from unittest.mock import MagicMock
from uuid import UUID
from threading import Event

import main
import provider_models
from chat_orchestration import ChatCatalogModel
from orchestrator import MODEL

if os.getenv("ORCHESTRA_AGENT_TEST_FIXTURE") != "1":
    raise RuntimeError("Use scripts/week1.py to start the isolated fixture.")

HISTORY = [dict(role=role, content=str(i)) for i, role in enumerate(("user", "assistant", "user", "assistant"))]

# Synthetic models with these IDs succeed. Primary models fail before generation.
SUCCESS = {UUID(int=1002), UUID(int=1003), UUID(int=1004)}


def catalog(body, token, correlation_id):
    candidate, = body.candidates
    return [ChatCatalogModel.model_validate({
        "modelId": candidate.model_id, "providerId": candidate.provider_id, "timeoutSeconds": 5,
        "baseUrl": "https://fixture.invalid/v1", "credentialReference": None,
        "providerModelKey": str(candidate.model_id), "contextWindowTokens": candidate.context_limit,
    })]


class TestTransport:
    def __init__(self, host, port, timeout):
        self.host = host
        self.stop = Event()

    def request(self, method, path, body, headers):
        assert method == "POST" and path == "/v1/chat/completions"
        self.payload = json.loads(body)

    def getresponse(self):
        response = MagicMock(status=200)
        response.__enter__.return_value = response
        if self.host == "integrate.api.nvidia.com":
            assert self.payload["model"] == MODEL
            request = json.loads(self.payload["messages"][-1]["content"])
            assert set(request) == {"message", "recentHistory"} and len(request["recentHistory"]) <= 2
            if request["message"] == "Follow up":
                assert request["recentHistory"] == HISTORY[-2:]
            category = "GENERAL_PURPOSE" if request["message"].startswith("Summarize") else "CODING"
            action = dict(tool="rank_models", taskCategory=category, complexity="high",
                          retryable="no retry" not in request["message"], needsClarification=False)
            response.read.return_value = json.dumps({"choices": [
                {"finish_reason": "stop", "message": {"content": json.dumps(action)}}]}).encode()
        else:
            assert self.host == "fixture.invalid"
            messages = self.payload["messages"]
            assert messages[-1]["role"] == "user"
            prompt = messages[-1]["content"]
            if os.getenv("ORCHESTRA_API_BASE_URL"):
                assert self.payload["model"] in ("a", "b", "Model 1002")
                return self.integrated(response, prompt)
            history = HISTORY if prompt == "Follow up" else []
            assert messages == [*history, {"role": "user", "content": prompt}]
            if "partial" in prompt:
                data = b'data: {"choices":[{"delta":{"content":"Partial"}}]}\n\n'
            elif "uncertain" in prompt:
                response.status = 503
                return response
            elif "outage" in prompt and UUID(self.payload["model"]) != UUID(int=1004):
                response.status = 401
                return response
            elif prompt != "First choice" and UUID(self.payload["model"]) not in SUCCESS:
                response.status = 429
                return response
            else:
                data = (b'data: {"choices":[{"delta":{"content":"Answer"},"finish_reason":"stop"}]}\n\n'
                        b'data: {"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":10}}\n\n'
                        b'data: [DONE]\n\n')
            response.headers = Message()
            response.headers["Content-Type"] = "text/event-stream"
            response.readline.side_effect = io.BytesIO(data).readline
        return response

    def integrated(self, response, prompt):
        # In this mode the gateway supplies the real catalog through one-use redemption.
        if prompt == "Retry this code" and self.payload["model"] == "a":
            response.status = 429
            return response
        usage = {"prompt_tokens": 20, "completion_tokens": 10}
        if not self.payload["stream"]:
            response.read.return_value = json.dumps({"choices": [
                {"finish_reason": "stop", "message": {"content": "Answer"}}], "usage": usage}).encode()
            return response
        response.headers = Message()
        response.headers["Content-Type"] = "text/event-stream"
        lines = [b'data: {"choices":[{"delta":{"content":"Answer"}}]}\n', b'\n']
        if prompt != "Unknown cost":
            lines += [b'data: {"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":10}}\n', b'\n']
        if prompt not in ("Known partial", "Unknown cost", "Cancel in progress"):
            lines += [b'data: [DONE]\n', b'\n']

        def read(_):
            if lines:
                return lines.pop(0)
            if prompt == "Cancel in progress":
                self.stop.wait(8)
                raise OSError
            return b""

        response.readline.side_effect = read
        return response

    def close(self):
        pass

    def interrupt(self):
        self.stop.set()


# This module is loaded only in the isolated child process. No outbound provider sockets.
provider_models.PublicHTTPSConnection = TestTransport
if not os.getenv("ORCHESTRA_API_BASE_URL"):
    main.load_chat_models = catalog
main.provider_key = lambda reference: "offline-test-only"
os.environ["ORCHESTRA_NEMOTRON_ENABLED"] = "true"
app = main.app
