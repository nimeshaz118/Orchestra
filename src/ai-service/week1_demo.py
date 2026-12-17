"""Offline rehearsal. Both prompts use the same synthetic catalog and signed private route."""
import argparse
import json
import os
from datetime import UTC, datetime, timedelta
from secrets import token_hex
from unittest.mock import patch
from uuid import UUID

from fastapi.testclient import TestClient

from main import ReadinessProvider, app, plan_signature

GENERAL = "Summarize the meeting about Python training."
CODING = "Write a Python function that returns the first repeated integer."


def uid(number: int) -> str:
    return str(UUID(int=number))


def fixture(message=CODING, now=None):
    now = now or datetime.now(UTC)
    candidates = []
    for offset, category in enumerate(("CODING", "GENERAL_PURPOSE")):
        for i, quality, latency, price in [(1, "0.94", 400, 2), (2, "0.70", 200, 1)]:
            candidates.append(dict(
                modelId=uid(i), providerId=uid(10+i), policyId=uid(100+offset*2+i),
                taskCategory=category, priority=1, enabled=True, departmentAllowed=True, healthy=True,
                capabilities=["chat", "coding"], contextLimit=1500, pricingId=uid(20+i), pricingVersion=1,
                effectiveFrom=(now-timedelta(days=1)).isoformat(), effectiveTo=None,
                inputUsdPerMillion=price, outputUsdPerMillion=price*4, quality=quality, latencyMs=latency,
                measuredAt=now.isoformat()))
    # Exactly 1,000 tokens under the service's conservative byte bound, including framing.
    return dict(schemaVersion="v1", requestId=uid(200), correlationId=uid(201), userId=uid(202),
                conversationId=uid(203), departmentId=uid(204), role="USER", policyVersion="a"*64,
                snapshotAt=now.isoformat(), expiresAt=(now+timedelta(seconds=60)).isoformat(),
                message=message, recentHistory=[dict(role="user", content="x"*(968-len(message.encode())))],
                maxInputTokens=1000, maxOutputTokens=500, availableCredits=2, creditsPerUsd=100,
                candidates=candidates)


def post(client, body, token):
    data = json.dumps(body).encode()
    correlation = body["correlationId"]
    return client.post("/internal/v1/plan", content=data, headers={
        "Content-Type": "application/json", "Authorization": f"Bearer {token}", "X-Correlation-Id": correlation,
        "X-Plan-Signature": plan_signature(token, "request", correlation, data)})


def health_demo(client, token):
    headers = {"Authorization": f"Bearer {token}"}
    providers = [ReadinessProvider(baseUrl=f"https://fixture{i}.invalid/v1", credentialReference=None,
                                   timeoutSeconds=2, modelKeys=["fixture"]) for i in range(2)]
    with patch("main.load_readiness_providers", return_value=providers):
        print("Simulated provider health. No upstream network calls.")
        print("No service token:", client.get("/health/ready").status_code)
        for active in (2, 1, 0):
            with patch("main.provider_is_ready", side_effect=lambda item: item in providers[:active]):
                live = client.get("/health/live", headers=headers)
                ready = client.get("/health/ready", headers=headers)
                assert live.status_code == 200 and ready.status_code == (200 if active else 503)
                assert ready.json()["eligibleProviderCount"] == active
                print(f"live={live.status_code} ready={ready.status_code}", json.dumps(ready.json()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--health", action="store_true", help="Simulate authentication and provider outages.")
    mode.add_argument("--json", action="store_true", help="Print the full synthetic requests and responses.")
    args = parser.parse_args()
    token = token_hex(32)
    with patch.dict(os.environ, ORCHESTRA_AI_SERVICE_TOKEN=token), TestClient(app) as client, \
            patch("provider_models.PublicHTTPSConnection", side_effect=AssertionError) as provider, \
            patch("main.request_catalog", side_effect=AssertionError) as catalog:
        if args.health:
            health_demo(client, token)
            provider.assert_not_called()
            catalog.assert_not_called()
            return
        records = []
        for message, budget, winner in [(GENERAL, 2, 2), (CODING, 2, 1), ("Now make it faster.", 2, 2),
                                        (CODING, "0.29", None)]:
            body = fixture(message) | {"availableCredits": budget}
            response = post(client, body, token)
            assert response.status_code == (200 if winner else 422), response.text
            assert response.content == post(client, body, token).content
            result = response.json()
            assert (result["ranked"][0]["modelId"] == uid(winner) if winner else
                    result["error"] == "NO_ELIGIBLE_MODEL")
            if args.json:
                records.append(dict(request=body, status=response.status_code, decision=result))
                continue
            print(f'\n{message}\n{result["profile"]["taskCategory"]}  budget={budget}  HTTP {response.status_code}')
            print(" ", result["profile"]["reason"], result["profile"]["complexity"])
            for rank in result["ranked"]:
                name = "A" if rank["modelId"] == uid(1) else "B"
                print(f'  {name}  score={float(rank["score"]):.3f}  credits={rank["estimatedCredits"]}  '
                      f'price v{rank["pricingVersion"]}')
            print("  Exclusions:", [item["reason"] for item in result["exclusions"]], result["error"] or "")
        provider.assert_not_called()
        catalog.assert_not_called()
        if args.json:
            print(json.dumps(records, indent=2))
            return
        print("\nRepeated decisions match. Provider connections = 0. Catalog calls = 0.")


if __name__ == "__main__":
    main()
