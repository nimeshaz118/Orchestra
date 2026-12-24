-- Earlier attempts retain their history. Only newly approved dispatches receive a grant.
BEGIN;
CREATE TABLE ai_orchestration.chat_execution_grant (
    routing_attempt_id uuid PRIMARY KEY REFERENCES ai_orchestration.request_routing_attempt(routing_attempt_id),
    execution_id uuid NOT NULL UNIQUE,
    body_digest char(64) NOT NULL,
    scope_digest char(64) NOT NULL,
    expires_at timestamptz NOT NULL,
    claimed_at timestamptz,
    latency_ms integer CHECK (latency_ms >= 0),
    CHECK (claimed_at IS NULL OR claimed_at < expires_at)
);
CREATE INDEX ix_unclaimed_chat_grant ON ai_orchestration.chat_execution_grant(expires_at)
    WHERE claimed_at IS NULL;
COMMIT;
