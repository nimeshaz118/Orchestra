BEGIN;

ALTER TABLE ai_orchestration.request_routing_attempt
    ADD COLUMN reconciled_at TIMESTAMPTZ NULL,
    ADD COLUMN reconciled_by_user_id UUID NULL
        REFERENCES ai_orchestration.app_user(user_id),
    ADD COLUMN reconciliation_confirmed_no_charge BOOLEAN NULL,
    ADD COLUMN reconciliation_note TEXT NULL,
    ADD CONSTRAINT ck_routing_attempt_reconciliation_audit CHECK (
        (reconciled_at IS NULL
         AND reconciled_by_user_id IS NULL
         AND reconciliation_confirmed_no_charge IS NULL
         AND reconciliation_note IS NULL)
        OR
        (reconciled_at IS NOT NULL
         AND reconciled_by_user_id IS NOT NULL
         AND reconciliation_confirmed_no_charge IS NOT NULL
         AND reconciliation_note IS NOT NULL
         AND LENGTH(BTRIM(reconciliation_note)) BETWEEN 1 AND 2000)
    );

COMMIT;
