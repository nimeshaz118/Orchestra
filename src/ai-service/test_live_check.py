"""Test laptop preflight using local fixtures only."""
import os
import unittest
from unittest.mock import patch

from live_check import approved_models
from main import ReadinessProvider


class LiveCommandTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, {}, clear=True))
        self.env = self.enterContext(patch("live_check.dotenv_values", return_value={
            "ORCHESTRA_NVIDIA_TEST_MODEL": "approved/nvidia",
            "ORCHESTRA_OPENROUTER_TEST_MODEL": "approved/router:free"}))
        self.enterContext(patch("live_check.provider_key", return_value="fixture-secret"))
        self.ready = self.enterContext(patch("live_check.provider_is_ready", return_value=True))
        self.catalog = self.enterContext(patch("live_check.load_readiness_providers"))

    def test_explicit_models_need_no_existing_database(self):
        result = approved_models()
        self.assertEqual(result, self.env.return_value)
        self.assertEqual(self.ready.call_count, 2)
        self.catalog.assert_not_called()
        self.assertNotIn("fixture-secret", str(result))

    def test_stops_before_generation_if_either_model_is_unavailable(self):
        self.ready.side_effect = [True, False]
        with self.assertRaises(SystemExit):
            approved_models()

    def test_local_catalog_never_silently_picks_among_multiple_models(self):
        self.env.return_value = {"ORCHESTRA_API_BASE_URL": "http://localhost:5000", "ORCHESTRA_AI_SERVICE_TOKEN": "svc"}
        self.catalog.return_value = [ReadinessProvider(baseUrl="https://integrate.api.nvidia.com/v1",
            credentialReference="NVIDIA_API_KEY", timeoutSeconds=5, modelKeys=["a", "b"])]
        with self.assertRaises(SystemExit):
            approved_models()
        self.ready.assert_not_called()

    def test_invalid_model_reference_rejected_without_printing_key(self):
        self.env.return_value["ORCHESTRA_NVIDIA_TEST_MODEL"] = "fixture-secret"
        with self.assertRaises(SystemExit) as error:
            approved_models()
        self.assertNotIn("fixture-secret", str(error.exception))
        self.ready.assert_not_called()
