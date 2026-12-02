BEGIN;
ALTER TABLE ai_orchestration.conversation
  ALTER COLUMN department_id DROP NOT NULL,
  ADD COLUMN is_archived BOOLEAN NOT NULL DEFAULT FALSE,
  ADD COLUMN version INTEGER NOT NULL DEFAULT 1,
  ADD CONSTRAINT ck_conversation_version CHECK (version > 0);

CREATE TABLE ai_orchestration.conversation_create_key (
  user_id UUID NOT NULL REFERENCES ai_orchestration.app_user(user_id),
  idempotency_key VARCHAR(150) NOT NULL,
  payload_hash CHAR(64) NOT NULL,
  conversation_id UUID NOT NULL REFERENCES ai_orchestration.conversation(conversation_id),
  PRIMARY KEY (user_id, idempotency_key)
);

CREATE TABLE ai_orchestration.conversation_message (
  message_id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
  sequence_id BIGINT GENERATED ALWAYS AS IDENTITY UNIQUE,
  conversation_id UUID NOT NULL REFERENCES ai_orchestration.conversation(conversation_id),
  request_id UUID NULL REFERENCES ai_orchestration.ai_request(request_id),
  model_id UUID NULL REFERENCES ai_orchestration.ai_model(model_id),
  role VARCHAR(20) NOT NULL CHECK (role IN ('USER','ASSISTANT','SYSTEM')),
  content TEXT NOT NULL,
  status VARCHAR(20) NOT NULL DEFAULT 'COMPLETED'
    CHECK (status IN ('COMPLETED','FAILED','CANCELLED')),
  created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  deleted_at TIMESTAMPTZ NULL
);
CREATE INDEX ix_conversation_message_page
  ON ai_orchestration.conversation_message (conversation_id, sequence_id DESC)
  WHERE deleted_at IS NULL;
CREATE UNIQUE INDEX ux_conversation_message_user_request
  ON ai_orchestration.conversation_message (request_id)
  WHERE request_id IS NOT NULL AND role = 'USER';
CREATE UNIQUE INDEX ux_conversation_message_assistant_request
  ON ai_orchestration.conversation_message (request_id)
  WHERE request_id IS NOT NULL AND role = 'ASSISTANT';

ALTER TABLE ai_orchestration.ai_request
  ADD COLUMN prompt_hash CHAR(64) NULL,
  ADD COLUMN chat_credit_account_id UUID NULL REFERENCES ai_orchestration.credit_account(credit_account_id),
  ADD COLUMN chat_pricing_id UUID NULL REFERENCES ai_orchestration.model_pricing(pricing_id),
  ADD COLUMN chat_reserved_credits NUMERIC(20,8) NOT NULL DEFAULT 0
    CHECK (chat_reserved_credits >= 0),
  ADD COLUMN chat_credits_per_usd NUMERIC(20,8) NOT NULL DEFAULT 1000
    CHECK (chat_credits_per_usd > 0);
COMMIT;
