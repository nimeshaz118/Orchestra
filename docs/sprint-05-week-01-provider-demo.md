# Sprint 05 Week 1 provider demo

Kalmith’s Week 1 work covers provider setup, shared chat calls, consistent replies and streaming, and provider smoke tests. The .NET conversation service still calls Python at `/internal/chat/stream`. Both that route and the existing `/internal/v1/chat` routes now reuse the same Python adapter.

## Task evidence

| Task | What to show |
| --- | --- |
| S5-02 · Baseline | The original branch at `6dddaed` passed 35 Python chat, catalog, and orchestration tests. Initially only NVIDIA was eligible in the local catalog. OpenRouter was later enabled with an approved chat model for the live checks. |
| S5-07 · Shared adapter | `ProviderChatAdapter` in `src/ai-service/provider_models.py` uses the existing transport for full JSON replies and SSE streams. The transport retains HTTPS, provider endpoint and key validation, timeouts, and cancellation. The two simulated provider options both use the same contract tests. |
| S5-12 · Common results | The orchestration route carries `providerResponseId`, `providerLatencyMs`, `finishReason`, and safe error information. Latency measures the time Python spends handling the provider call in milliseconds. Confirmed usage is forwarded as input and output token counts. A stream with only interim usage finishes with `outcome_uncertain`. |
| S5-17 · Live smoke | NVIDIA and OpenRouter each passed one full reply and one streamed reply. All four checks returned visible text and confirmed token usage. |

## Five-minute mentor walkthrough

1. **Introduce the change.** “The two Python chat routes used to handle provider responses differently. I moved the provider calls and parsing behind one adapter. Each route still gives its callers the response format they expect.” Open `ProviderChatAdapter` and point to `complete` for a full reply and `stream` for streamed replies.
2. **Run the simulated tests.** Show the test that exercises NVIDIA-style and OpenAI-compatible responses in both modes. Then show the test for interim-only token counts. “Both providers produce the same fields. If final token usage is missing, Orchestra records the outcome as uncertain so it can reconcile the request.”
3. **Show the live evidence below or repeat the smoke checks.** Point to `receivedText`, `finishReason`, `usage`, and `providerLatencyMs`. The smoke command prints these fields without printing the reply text or authentication headers.
4. **Summarize the result.** “I verified full replies and streaming against two live provider endpoints, NVIDIA and OpenRouter. Both returned visible text and token counts.” The team’s plan-only demo is separate from the live smoke command and should make zero provider calls.

Run the two simulated cases from the repository root in PowerShell. Only the upstream provider connection and catalog lookup are simulated. Both tests exercise the existing FastAPI routes.

```powershell
Set-Location src/ai-service
& .\.venv\Scripts\python.exe -m unittest -v `
    test_chat_orchestration.PrivateChatTests.test_nvidia_and_openai_compatible_options_share_the_chat_contract `
    test_chat_orchestration.PrivateChatTests.test_stream_with_only_interim_usage_keeps_billing_uncertain
```

Expected result is `Ran 2 tests` followed by `OK`. The full Python suite passed all 38 tests. To rerun it, use `& .\.venv\Scripts\python.exe -m unittest -v`. If the virtual environment has not been set up, follow the [AI service setup](../src/ai-service/README.md#3-set-up-python-and-install-dependencies) first.

## Live evidence recorded on 17 December 2026

NVIDIA model `nvidia/nemotron-3.5-lightning-30b-a3b`, using the live provider transport with the documented direct-answer option for this smoke check. The earlier 16- and 64-token attempts with reasoning enabled reached the token limit before returning visible text. [NVIDIA model guide](https://docs.nvidia.com/nim/large-language-models/2.0.10/get-started/advanced/get-started-nemotron-3.5-lightning)

| Mode | Time (UTC) | Outcome | Tokens in / out | Latency | Provider response ID |
| --- | --- | --- | --- | --- | --- |
| Full reply | 08:29:40 | Passed, visible text, finish `stop` | 21 / 2 | 998 ms | `chatcmpl-93d015b7-3898-4dc4-9eb0-dcb95ee1d11c` |
| Stream | 08:29:41 | Passed, visible text, finish `stop` | 21 / 2 | 706 ms | `chatcmpl-fe463830-ae77-4438-9374-ddb52a8057e0` |

OpenRouter model `nvidia/nemotron-3-ultra-550b-a55b:free`, selected from the enabled .NET catalog and exercised through the OpenRouter endpoint.

| Mode | Time (UTC) | Outcome | Tokens in / out | Latency | Provider response ID |
| --- | --- | --- | --- | --- | --- |
| Full reply | 09:12:26 | Passed, visible text, finish `stop` | 21 / 15 | 1,305 ms | `gen-1797498744-WOEV0HdIJn1IHloI2sSb` |
| Stream | 09:12:26 | Passed, visible text, finish `stop` | 21 / 21 | 731 ms | `gen-1797498745-z6fnTgBqhOnnSm594Jqz` |

These were adapter smoke checks against the approved test models. The full application flow through .NET and credit settlement is tested separately.

## Repeat the live check

With PostgreSQL and the .NET API running, use the [local service configuration](conversations-local.md#local-configuration). The smoke command uses the enabled .NET catalog and the Python service’s configured provider credential reference. `--list` contacts only the local catalog. `--live` sends two provider calls using the fixed prompt `Reply with OK only.` and a 64-token output limit per call.

```powershell
# From src/ai-service
& .\.venv\Scripts\python.exe -m provider_smoke --list
& .\.venv\Scripts\python.exe -m provider_smoke --live `
    --provider integrate.api.nvidia.com `
    --model nvidia/nemotron-3.5-lightning-30b-a3b --no-thinking
& .\.venv\Scripts\python.exe -m provider_smoke --live `
    --provider openrouter.ai `
    --model 'nvidia/nemotron-3-ultra-550b-a55b:free'
```

Use the hostname and model shown by `--list` if the approved models change. `--no-thinking` is optional and applies only to providers and models that support it. Save both JSON result rows from each run. Each row should show `"passed": true` with visible text and reported usage.
