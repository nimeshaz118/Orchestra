"""Run a bounded smoke check against an approved catalog model."""

import argparse
import json
import os
from contextlib import closing
from datetime import datetime, timezone
from http.client import HTTPException as HttpClientError
from time import monotonic
from urllib.parse import urlsplit

from dotenv import load_dotenv
from fastapi import HTTPException
from langchain_core.messages import HumanMessage

from main import PROVIDER_ENV_FILE, READINESS_PROVIDERS, provider_is_ready, registered_endpoint, request_catalog
from provider_models import ProviderCall, ProviderChatAdapter, ProviderError, ProviderUsage

SMOKE_MAX_OUTPUT_TOKENS = 64


def report(provider: str, model: str, mode: str, started: float, *, received_text: bool = False,
           response_id: str | None = None, reason: str | None = None, usage: ProviderUsage | None = None,
           error: str | None = None) -> bool:
    passed = error is None and received_text and usage is not None
    print(json.dumps({
        "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"), "source": "live",
        "provider": provider, "model": model, "mode": mode, "passed": passed,
        "receivedText": received_text, "providerResponseId": response_id, "finishReason": reason,
        "providerLatencyMs": round((monotonic() - started) * 1000),
        "usage": usage.model_dump(by_alias=True, exclude={"provider_usage_id"}) if usage is not None else None,
        "error": error or (None if passed else "MISSING_TEXT_OR_USAGE"),
    }))
    return passed


def smoke(adapter: ProviderChatAdapter, provider: str) -> bool:
    messages = [HumanMessage("Reply with OK only.")]
    started = monotonic()
    try:
        reply = adapter.complete(messages)
    except ProviderError as error:
        full_passed = report(provider, adapter.model, "full", started, error=error.category)
    else:
        full_passed = report(provider, adapter.model, "full", started, received_text=bool(reply.text.strip()),
                             response_id=reply.response_id, reason=reply.finish_reason, usage=reply.usage)

    started = monotonic()
    received_text = False
    response_id = None
    reason = None
    usage = None
    error_category = None
    try:
        with closing(adapter.stream(messages, ProviderCall())) as chunks:
            for chunk in chunks:
                received_text |= bool(chunk.text.strip())
                response_id = chunk.response_id
                reason = chunk.finish_reason or reason
                usage = chunk.usage or usage
    except ProviderError as error:
        error_category = error.category
    stream_passed = report(provider, adapter.model, "stream", started, received_text=received_text,
                           response_id=response_id, reason=reason, usage=usage, error=error_category)
    return full_passed and stream_passed


def check_access(providers) -> bool:
    """Verify an approved model is listed at each host without generating a completion."""
    both_ready = True
    for host in ("integrate.api.nvidia.com", "openrouter.ai"):
        records = [p for p in providers if urlsplit(p.base_url).hostname == host and p.model_keys]
        ready = any(item.credential_reference and provider_is_ready(item) for item in records)
        print(json.dumps({"provider": host, "mode": "model-list", "enabledRecords": len(records),
                          "ready": ready, "generationTested": False}))
        both_ready &= ready
    return both_ready


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--list", action="store_true", help="List enabled catalog models without contacting providers.")
    mode.add_argument("--check", "--check-access", action="store_true",
                      help="Check NVIDIA and OpenRouter model listings without sending chat prompts.")
    mode.add_argument("--live", action="store_true", help="Send one full and one streamed request to the chosen model.")
    parser.add_argument("--provider", help="Approved provider hostname as shown by --list.")
    parser.add_argument("--model", help="Approved provider model key as shown by --list.")
    parser.add_argument("--no-thinking", action="store_true",
                        help="Disable reasoning for this test if the selected model supports enable_thinking.")
    args = parser.parse_args()
    if args.live and (not args.provider or not args.model):
        parser.error("--live requires --provider and --model")

    load_dotenv(PROVIDER_ENV_FILE, interpolate=False)
    token = os.environ.get("ORCHESTRA_AI_SERVICE_TOKEN")
    if not token:
        print("Catalog unavailable. Set ORCHESTRA_AI_SERVICE_TOKEN for the .NET catalog.")
        return 1
    try:
        raw_catalog = request_catalog(token, "/internal/v1/readiness/providers")
        if raw_catalog is None:
            raise ValueError("Catalog did not return an authenticated response.")
        providers = READINESS_PROVIDERS.validate_json(raw_catalog)
    except (OSError, HttpClientError, ValueError):
        print("Catalog unavailable. Check that the .NET API, database, and service authentication are ready.")
        return 1

    if args.check:
        return 0 if check_access(providers) else 1

    if args.list:
        for provider in providers:
            print(json.dumps({"provider": urlsplit(provider.base_url).hostname, "models": provider.model_keys}))
        if not providers:
            print("The catalog returned no enabled chat models.")
        return 0 if providers else 1

    matches = [item for item in providers
               if urlsplit(item.base_url).hostname == args.provider and args.model in item.model_keys]
    if len(matches) != 1:
        print("Choose a provider and model with exactly one enabled catalog record.")
        return 1
    try:
        endpoint = registered_endpoint(matches[0], timeout_limit=20)
    except HTTPException:
        print("Provider configuration is unavailable. Check the registered URL and approved credential reference.")
        return 1
    adapter = ProviderChatAdapter(endpoint, args.model, max_output_tokens=SMOKE_MAX_OUTPUT_TOKENS,
                                  enable_thinking=False if args.no_thinking else None)
    return 0 if smoke(adapter, args.provider) else 1


if __name__ == "__main__":
    raise SystemExit(main())
