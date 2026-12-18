BEGIN;

ALTER TABLE ai_orchestration.ai_request
    ADD COLUMN task_category VARCHAR(30) NOT NULL DEFAULT 'GENERAL_PURPOSE',
    ADD COLUMN chat_selection_policy_id UUID NULL
        REFERENCES ai_orchestration.model_selection_policy(policy_id),
    ADD COLUMN chat_budget_cap_usd NUMERIC(20,8) NULL,
    ADD CONSTRAINT ck_ai_request_task_category
        CHECK (task_category IN ('GENERAL_PURPOSE', 'CODING')),
    ADD CONSTRAINT ck_ai_request_chat_budget_cap
        CHECK (chat_budget_cap_usd IS NULL OR chat_budget_cap_usd >= 0);

ALTER TABLE ai_orchestration.request_routing_attempt
    ADD COLUMN routing_policy_id UUID NULL
        REFERENCES ai_orchestration.routing_policy(policy_id),
    ADD COLUMN pricing_id UUID NULL
        REFERENCES ai_orchestration.model_pricing(pricing_id),
    ADD COLUMN input_cost_per_million_tokens NUMERIC(20,8) NULL,
    ADD COLUMN output_cost_per_million_tokens NUMERIC(20,8) NULL,
    ADD COLUMN input_tokens INTEGER NULL,
    ADD COLUMN output_tokens INTEGER NULL,
    ADD COLUMN monetary_cost NUMERIC(20,10) NULL,
    ADD COLUMN reserved_credits NUMERIC(20,8) NOT NULL DEFAULT 0,
    ADD COLUMN credits_consumed NUMERIC(20,8) NULL;

ALTER TABLE ai_orchestration.request_routing_attempt
    DROP CONSTRAINT ck_routing_attempt_status,
    ADD CONSTRAINT ck_routing_attempt_status CHECK (status IN (
        'SELECTED', 'SENT', 'SUCCEEDED', 'FAILED', 'TIMED_OUT', 'UNKNOWN',
        'CANCELLED', 'NOT_STARTED'
    )),
    ADD CONSTRAINT ck_routing_attempt_usage_pair CHECK (
        (input_tokens IS NULL AND output_tokens IS NULL)
        OR (input_tokens IS NOT NULL AND output_tokens IS NOT NULL)
    ),
    ADD CONSTRAINT ck_routing_attempt_pricing_snapshot_pair CHECK (
        (input_cost_per_million_tokens IS NULL AND output_cost_per_million_tokens IS NULL)
        OR (input_cost_per_million_tokens IS NOT NULL AND output_cost_per_million_tokens IS NOT NULL)
    ),
    ADD CONSTRAINT ck_routing_attempt_usage_values CHECK (
        (input_tokens IS NULL OR input_tokens >= 0)
        AND (output_tokens IS NULL OR output_tokens >= 0)
        AND (monetary_cost IS NULL OR monetary_cost >= 0)
        AND (input_cost_per_million_tokens IS NULL OR input_cost_per_million_tokens >= 0)
        AND (output_cost_per_million_tokens IS NULL OR output_cost_per_million_tokens >= 0)
        AND reserved_credits >= 0
        AND (credits_consumed IS NULL OR credits_consumed >= 0)
    );

ALTER TABLE ai_orchestration.credit_ledger_entry
    ADD COLUMN routing_attempt_id UUID NULL
        REFERENCES ai_orchestration.request_routing_attempt(routing_attempt_id);

CREATE INDEX ix_credit_ledger_routing_attempt
    ON ai_orchestration.credit_ledger_entry (routing_attempt_id)
    WHERE routing_attempt_id IS NOT NULL;

CREATE UNIQUE INDEX ux_credit_ledger_attempt_settlement
    ON ai_orchestration.credit_ledger_entry (routing_attempt_id, entry_type)
    WHERE routing_attempt_id IS NOT NULL
      AND entry_type IN ('CONSUME', 'RELEASE');

INSERT INTO ai_orchestration.request_routing_attempt (
    request_id,
    attempt_number,
    model_id,
    provider_request_id,
    routing_reason,
    status,
    error_code,
    started_at,
    completed_at,
    pricing_id,
    input_cost_per_million_tokens,
    output_cost_per_million_tokens,
    input_tokens,
    output_tokens,
    monetary_cost,
    reserved_credits,
    credits_consumed
)
SELECT request.request_id,
       1,
       request.selected_model_id,
       request.provider_request_id,
       'Backfilled from existing request selection',
       CASE request.status
           WHEN 'COMPLETED' THEN 'SUCCEEDED'
           WHEN 'FAILED' THEN 'FAILED'
           WHEN 'CANCELLED' THEN 'CANCELLED'
           WHEN 'TIMED_OUT' THEN 'TIMED_OUT'
           WHEN 'RECONCILIATION_REQUIRED' THEN 'UNKNOWN'
           WHEN 'PROCESSING' THEN 'SENT'
           ELSE 'SELECTED'
       END,
       request.failure_code,
       COALESCE(request.started_at, request.requested_at),
       CASE
           WHEN request.status IN ('QUEUED', 'PROCESSING') THEN NULL
           WHEN request.completed_at IS NULL THEN NULL
           ELSE GREATEST(
               request.completed_at,
               COALESCE(request.started_at, request.requested_at)
           )
       END,
       request.chat_pricing_id,
       pricing.input_cost_per_million_tokens,
       pricing.output_cost_per_million_tokens,
       usage.input_tokens,
       usage.output_tokens,
       usage.monetary_cost,
       request.chat_reserved_credits,
       usage.credits_consumed
FROM ai_orchestration.ai_request AS request
LEFT JOIN ai_orchestration.usage_record AS usage
  ON usage.request_id = request.request_id
LEFT JOIN ai_orchestration.model_pricing AS pricing
  ON pricing.pricing_id = request.chat_pricing_id
WHERE request.selected_model_id IS NOT NULL
  AND NOT EXISTS (
      SELECT 1
      FROM ai_orchestration.request_routing_attempt AS attempt
      WHERE attempt.request_id = request.request_id
  );

COMMIT;
