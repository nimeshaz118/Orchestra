"""Select approved model IDs without sending chat prompts. Imported only by week2.py --live."""
import os
import re
from http.client import HTTPException as HttpClientError
from urllib.parse import urlsplit

from dotenv import dotenv_values
from fastapi import HTTPException

from main import PROVIDER_ENV_FILE, ReadinessProvider, load_readiness_providers, provider_is_ready, provider_key

HOSTS = {"NVIDIA": "https://integrate.api.nvidia.com/v1", "OPENROUTER": "https://openrouter.ai/api/v1"}


def approved_models():
    values = dotenv_values(PROVIDER_ENV_FILE, interpolate=False)
    selected = {}
    catalog = None
    for name, base in HOSTS.items():
        reference = name + "_API_KEY"
        try:
            key = provider_key(reference)
        except HTTPException:
            raise SystemExit(f"Set {reference} locally in src/ai-service/.env.") from None
        setting = "ORCHESTRA_" + name + "_TEST_MODEL"
        model = os.getenv(setting) or values.get(setting)
        if not model:
            if catalog is None:
                catalog = []
                origin = os.getenv("ORCHESTRA_API_BASE_URL") or values.get("ORCHESTRA_API_BASE_URL", "")
                token = os.getenv("ORCHESTRA_AI_SERVICE_TOKEN") or values.get("ORCHESTRA_AI_SERVICE_TOKEN")
                if origin and token and urlsplit(origin).hostname in ("localhost", "127.0.0.1", "::1"):
                    os.environ["ORCHESTRA_API_BASE_URL"] = origin
                    try:
                        catalog = load_readiness_providers(token)
                    except (ValueError, OSError, HttpClientError):
                        pass
            options = {k for p in catalog if p.base_url.rstrip("/") == base and p.credential_reference == reference
                       for k in p.model_keys}
            if len(options) != 1:
                raise SystemExit(f"Set {setting} to one approved low-cost CHAT model ID in src/ai-service/.env.")
            model = options.pop()
        if not re.fullmatch(r"[a-zA-Z0-9_.:/-]{1,200}", model) or key in model or model.startswith(("sk-", "nvapi-")):
            raise SystemExit(f"Invalid model ID in {setting}.")
        check = ReadinessProvider(baseUrl=base, credentialReference=reference, timeoutSeconds=5, modelKeys=[model])
        if not provider_is_ready(check):
            raise SystemExit(f"{name} did not list the selected model. Check its key, model ID and access.")
        selected[setting] = model
    print("Both models listed. Sending one sample per provider, up to 128 output tokens each.", flush=True)
    return selected
