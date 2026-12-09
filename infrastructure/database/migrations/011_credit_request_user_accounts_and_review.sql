BEGIN;

ALTER TABLE ai_orchestration.credit_account
    ADD COLUMN IF NOT EXISTS user_id UUID;

ALTER TABLE ai_orchestration.credit_account
    DROP CONSTRAINT IF EXISTS ck_credit_account_scope;

ALTER TABLE ai_orchestration.credit_account
    ADD CONSTRAINT ck_credit_account_scope CHECK (
        (scope_type = 'ORGANIZATION' AND department_id IS NULL AND user_id IS NULL)
        OR
        (scope_type = 'DEPARTMENT' AND department_id IS NOT NULL AND user_id IS NULL)
        OR
        (scope_type = 'USER' AND department_id IS NULL AND user_id IS NOT NULL)
    );

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'credit_account_user_id_fkey'
          AND conrelid = 'ai_orchestration.credit_account'::regclass
    ) THEN
        ALTER TABLE ai_orchestration.credit_account
            ADD CONSTRAINT credit_account_user_id_fkey
            FOREIGN KEY (user_id) REFERENCES ai_orchestration.app_user(user_id);
    END IF;
END;
$$;

CREATE UNIQUE INDEX IF NOT EXISTS ux_one_credit_account_per_user
    ON ai_orchestration.credit_account (user_id)
    WHERE scope_type = 'USER';

ALTER TABLE ai_orchestration.credit_ledger_entry
    ADD COLUMN IF NOT EXISTS credit_request_id UUID;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'credit_ledger_entry_credit_request_id_fkey'
          AND conrelid = 'ai_orchestration.credit_ledger_entry'::regclass
    ) THEN
        ALTER TABLE ai_orchestration.credit_ledger_entry
            ADD CONSTRAINT credit_ledger_entry_credit_request_id_fkey
            FOREIGN KEY (credit_request_id)
            REFERENCES ai_orchestration.additional_credit_request(additional_credit_request_id);
    END IF;
END;
$$;

CREATE UNIQUE INDEX IF NOT EXISTS ux_credit_ledger_credit_request_allocation
    ON ai_orchestration.credit_ledger_entry (credit_request_id)
    WHERE credit_request_id IS NOT NULL AND entry_type = 'ALLOCATION';

CREATE OR REPLACE PROCEDURE ai_orchestration.api_review_additional_credit_request(
    IN p_credit_request_id UUID,
    IN p_reviewer_id UUID,
    IN p_decision VARCHAR(20),
    IN p_decision_note TEXT,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_request ai_orchestration.additional_credit_request%ROWTYPE;
    v_account ai_orchestration.credit_account%ROWTYPE;
BEGIN
    IF p_decision IS NULL OR p_decision NOT IN ('APPROVED', 'REJECTED') THEN
        RAISE EXCEPTION 'Credit request decision must be APPROVED or REJECTED.'
            USING ERRCODE = '22023';
    END IF;

    IF p_decision_note IS NOT NULL AND LENGTH(p_decision_note) > 2000 THEN
        RAISE EXCEPTION 'Credit request decision note cannot exceed 2000 characters.'
            USING ERRCODE = '22023';
    END IF;

    SELECT *
    INTO v_request
    FROM ai_orchestration.additional_credit_request
    WHERE additional_credit_request_id = p_credit_request_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Credit request was not found.'
            USING ERRCODE = 'P0002';
    END IF;

    IF v_request.status <> 'PENDING' THEN
        RAISE EXCEPTION 'Only pending credit requests can be reviewed.'
            USING ERRCODE = 'P0001';
    END IF;

    UPDATE ai_orchestration.additional_credit_request
    SET status = p_decision,
        reviewed_by_user_id = p_reviewer_id,
        reviewed_at = NOW(),
        decision_note = NULLIF(BTRIM(p_decision_note), '')
    WHERE additional_credit_request_id = p_credit_request_id
    RETURNING * INTO v_request;

    IF p_decision = 'APPROVED' THEN
        INSERT INTO ai_orchestration.credit_account (
            scope_type,
            user_id,
            available_credits,
            reserved_credits,
            version
        )
        VALUES (
            'USER',
            v_request.requested_by_user_id,
            v_request.requested_credits,
            0,
            1
        )
        ON CONFLICT (user_id) WHERE scope_type = 'USER'
        DO UPDATE SET
            available_credits =
                ai_orchestration.credit_account.available_credits + EXCLUDED.available_credits,
            version = ai_orchestration.credit_account.version + 1
        RETURNING * INTO v_account;

        INSERT INTO ai_orchestration.credit_ledger_entry (
            credit_account_id,
            credit_request_id,
            entry_type,
            amount,
            available_delta,
            reserved_delta,
            available_balance_after,
            reserved_balance_after,
            idempotency_key,
            description,
            correlation_id,
            performed_by_user_id
        )
        VALUES (
            v_account.credit_account_id,
            p_credit_request_id,
            'ALLOCATION',
            v_request.requested_credits,
            v_request.requested_credits,
            0,
            v_account.available_credits,
            v_account.reserved_credits,
            'credit-request:' || p_credit_request_id::TEXT || ':approved',
            COALESCE(NULLIF(BTRIM(p_decision_note), ''), 'Credit request approved'),
            gen_random_uuid(),
            p_reviewer_id
        );
    END IF;

    OPEN p_rows FOR
        SELECT request.additional_credit_request_id,
               request.department_id,
               request.requested_by_user_id,
               request.requested_credits,
               request.reason,
               request.status,
               request.reviewed_by_user_id,
               request.reviewed_at,
               request.decision_note,
               request.created_at,
               request.updated_at,
               account.available_credits
        FROM ai_orchestration.additional_credit_request AS request
        LEFT JOIN ai_orchestration.credit_account AS account
          ON account.scope_type = 'USER'
         AND account.user_id = request.requested_by_user_id
        WHERE request.additional_credit_request_id = p_credit_request_id;
END;
$$;

COMMIT;
