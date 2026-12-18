"""Show the signed planning flow with a synthetic catalog. No answer generation."""
import argparse
import json
import os
from contextlib import ExitStack
from secrets import token_hex
from unittest.mock import patch

from dotenv import load_dotenv
from fastapi.testclient import TestClient

from main import PROVIDER_ENV_FILE, app, plan_signature
from orchestrator import MODEL
from week1_demo import fixture, post, uid

ACTION = dict(tool="rank_models", taskCategory="CODING", complexity="low",
              retryable=True, needsClarification=False)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--live-intent", action="store_true",
                        help="Send the example prompt and two messages to NVIDIA once. May use quota.")
    args = parser.parse_args()
    token = token_hex(32)
    body = fixture("Can you make it faster?") | {
        "intentMode": "nemotron",
        "recentHistory": [{"role": "user", "content": "Old topic"},
                          {"role": "user", "content": "Write a Python function for repeated IDs."},
                          {"role": "assistant", "content": "def repeat(ids): return [i for i in ids if ids.count(i)>1]"}]}
    with ExitStack() as stack:
        if args.live_intent:
            load_dotenv(PROVIDER_ENV_FILE, interpolate=False)
            if os.getenv("ORCHESTRA_NEMOTRON_ENABLED", "").lower() != "true":
                raise SystemExit("Enable ORCHESTRA_NEMOTRON_ENABLED=true and set NVIDIA_API_KEY first.")
            print("Live NVIDIA intent call with sample text. Ranking uses synthetic models.")
        else:
            print("Simulated Nemotron response. No external requests.")
            stack.enter_context(patch.dict(os.environ, ORCHESTRA_NEMOTRON_ENABLED="true"))
            stack.enter_context(patch("main.provider_key", return_value="demo-only"))
            stack.enter_context(patch("provider_models.PublicHTTPSConnection", side_effect=AssertionError))
            mock = stack.enter_context(patch("provider_models.ProviderEndpoint.request_json", return_value={
                "choices": [{"finish_reason": "stop", "message": {"content": json.dumps(ACTION)}}]}))
        stack.enter_context(patch.dict(os.environ, ORCHESTRA_AI_SERVICE_TOKEN=token))
        client = stack.enter_context(TestClient(app))
        response = post(client, body, token)
        if not args.live_intent:
            mock.assert_called_once()
        if response.status_code not in (200, 422) or response.headers.get("X-Plan-Signature") != plan_signature(
                token, "decision", body["correlationId"], response.content):
            raise SystemExit(f"Planning failed (HTTP {response.status_code}). Check NVIDIA access, model and configuration.")
        result = response.json()
        print(MODEL, body["message"])
        print("Profile", result["profile"])
        if result["error"]:
            raise SystemExit(result["error"])
        print("Local rank_models result")
        for position, candidate in enumerate(result["ranked"], 1):
            name = "A" if candidate["modelId"] == uid(1) else "B"
            action = "first choice" if position == 1 else (
                "eligible backup" if candidate["modelId"] in result["fallbackModelIds"] else "no automatic retry")
            print(f'  {position}. {name}  score={float(candidate["score"]):.3f}  '
                  f'credits={candidate["estimatedCredits"]}  {action}')
        print("No answer dispatched. No Orchestra credits reserved.")


if __name__ == "__main__":
    main()
