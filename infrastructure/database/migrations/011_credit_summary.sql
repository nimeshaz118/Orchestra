BEGIN;

CREATE OR REPLACE PROCEDURE ai_orchestration.api_get_credit_summary(
    IN p_user_id UUID,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
DECLARE
    v_department_id UUID;
    v_credit_account_id UUID;
    v_available NUMERIC(20,8);
    v_reserved NUMERIC(20,8);
    v_credit_limit NUMERIC(20,8);
    v_period_type VARCHAR(20);
    v_warning_threshold NUMERIC(5,2);
    v_critical_threshold NUMERIC(5,2);
    v_period_start TIMESTAMPTZ;
    v_reset_at TIMESTAMPTZ;
    v_used NUMERIC(20,8);
    v_threshold_state VARCHAR(20);
    v_now TIMESTAMPTZ := statement_timestamp();
BEGIN
    SELECT department_id
    INTO v_department_id
    FROM ai_orchestration.app_user
    WHERE user_id = p_user_id
        AND role_code = 'USER'
        AND status = 'ACTIVE'
        AND deleted_at IS NULL;

    IF NOT FOUND OR v_department_id IS NULL THEN
        OPEN p_rows FOR
            SELECT NULL::NUMERIC(20,8), NULL::NUMERIC(20,8),
                   NULL::NUMERIC(20,8), NULL::NUMERIC(20,8),
                   NULL::TIMESTAMPTZ, NULL::VARCHAR
            WHERE FALSE;
        RETURN;
    END IF;

    SELECT credit_account_id, available_credits, reserved_credits
    INTO v_credit_account_id, v_available, v_reserved
    FROM ai_orchestration.credit_account
    WHERE (scope_type = 'DEPARTMENT' AND department_id = v_department_id)
        OR (scope_type = 'ORGANIZATION' AND department_id IS NULL)
    ORDER BY CASE WHEN scope_type = 'DEPARTMENT' THEN 0 ELSE 1 END
    LIMIT 1;

    IF NOT FOUND THEN
        OPEN p_rows FOR
            SELECT NULL::NUMERIC(20,8), NULL::NUMERIC(20,8),
                   NULL::NUMERIC(20,8), NULL::NUMERIC(20,8),
                   NULL::TIMESTAMPTZ, NULL::VARCHAR
            WHERE FALSE;
        RETURN;
    END IF;

    SELECT credit_limit, period_type,
           warning_threshold_percent, critical_threshold_percent
    INTO v_credit_limit, v_period_type,
         v_warning_threshold, v_critical_threshold
    FROM ai_orchestration.quota_policy
    WHERE is_active
        AND effective_from <= v_now
        AND (effective_to IS NULL OR effective_to > v_now)
        AND ((scope_type = 'DEPARTMENT' AND department_id = v_department_id)
             OR (scope_type = 'ORGANIZATION' AND department_id IS NULL))
    ORDER BY CASE WHEN scope_type = 'DEPARTMENT' THEN 0 ELSE 1 END
    LIMIT 1;

    IF NOT FOUND THEN
        OPEN p_rows FOR
            SELECT NULL::NUMERIC(20,8), NULL::NUMERIC(20,8),
                   NULL::NUMERIC(20,8), NULL::NUMERIC(20,8),
                   NULL::TIMESTAMPTZ, NULL::VARCHAR
            WHERE FALSE;
        RETURN;
    END IF;

    CASE v_period_type
        WHEN 'DAILY' THEN
            v_period_start := date_trunc('day', v_now AT TIME ZONE 'UTC') AT TIME ZONE 'UTC';
            v_reset_at := v_period_start + INTERVAL '1 day';
        WHEN 'WEEKLY' THEN
            v_period_start := date_trunc('week', v_now AT TIME ZONE 'UTC') AT TIME ZONE 'UTC';
            v_reset_at := v_period_start + INTERVAL '1 week';
        WHEN 'MONTHLY' THEN
            v_period_start := date_trunc('month', v_now AT TIME ZONE 'UTC') AT TIME ZONE 'UTC';
            v_reset_at := v_period_start + INTERVAL '1 month';
    END CASE;

    SELECT GREATEST(COALESCE(SUM(
        CASE
            WHEN entry_type = 'CONSUME' THEN amount
            WHEN entry_type = 'REFUND' THEN -amount
            ELSE 0
        END
    ), 0), 0)
    INTO v_used
    FROM ai_orchestration.credit_ledger_entry
    WHERE credit_account_id = v_credit_account_id
        AND created_at >= v_period_start
        AND created_at < v_reset_at
        AND entry_type IN ('CONSUME', 'REFUND');

    v_threshold_state := CASE
        WHEN v_used > 0 AND v_used >= v_credit_limit THEN 'EXCEEDED'
        WHEN v_credit_limit > 0
             AND v_used * 100 >= v_credit_limit * v_critical_threshold THEN 'CRITICAL'
        WHEN v_credit_limit > 0
             AND v_used * 100 >= v_credit_limit * v_warning_threshold THEN 'WARNING'
        ELSE 'NORMAL'
    END;

    OPEN p_rows FOR
        SELECT v_credit_limit, v_reserved, v_used, v_available,
               v_reset_at, v_threshold_state;
END;
$$;

CREATE OR REPLACE PROCEDURE ai_orchestration.api_list_credit_transactions(
    IN p_user_id UUID,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
BEGIN
    OPEN p_rows FOR
        WITH target_user AS (
            SELECT department_id
            FROM ai_orchestration.app_user
            WHERE user_id = p_user_id
              AND role_code = 'USER'
              AND status = 'ACTIVE'
              AND deleted_at IS NULL
        ),
        selected_account AS (
            SELECT account.credit_account_id
            FROM target_user user_scope
            JOIN ai_orchestration.credit_account account
              ON (account.scope_type = 'DEPARTMENT'
                  AND account.department_id = user_scope.department_id)
              OR (account.scope_type = 'ORGANIZATION'
                  AND account.department_id IS NULL)
            ORDER BY CASE WHEN account.scope_type = 'DEPARTMENT' THEN 0 ELSE 1 END
            LIMIT 1
        )
        SELECT entry.ledger_entry_id,
               entry.entry_type,
               entry.amount,
               entry.available_delta,
               entry.reserved_delta,
               entry.available_balance_after,
               entry.reserved_balance_after,
               entry.request_id,
               entry.description,
               entry.created_at
        FROM ai_orchestration.credit_ledger_entry entry
        JOIN selected_account account
          ON account.credit_account_id = entry.credit_account_id
        ORDER BY entry.created_at DESC, entry.ledger_entry_id DESC;
END;
$$;

CREATE OR REPLACE PROCEDURE ai_orchestration.api_get_personal_usage_summary(
    IN p_user_id UUID,
    IN p_from TIMESTAMPTZ,
    IN p_to_exclusive TIMESTAMPTZ,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
BEGIN
    OPEN p_rows FOR
        WITH personal_requests AS (
            SELECT request.request_id,
                   request.status,
                   request.selected_model_id,
                   request.chat_reserved_credits
            FROM ai_orchestration.ai_request request
            JOIN ai_orchestration.conversation conversation
              ON conversation.conversation_id = request.conversation_id
            JOIN ai_orchestration.app_user app_user
              ON app_user.user_id = conversation.user_id
            WHERE app_user.user_id = p_user_id
              AND app_user.role_code = 'USER'
              AND app_user.status = 'ACTIVE'
              AND app_user.deleted_at IS NULL
              AND request.requested_at >= p_from
              AND request.requested_at < p_to_exclusive
        ),
        personal_messages AS (
            SELECT message.message_id
            FROM ai_orchestration.conversation_message message
            JOIN ai_orchestration.conversation conversation
              ON conversation.conversation_id = message.conversation_id
            JOIN ai_orchestration.app_user app_user
              ON app_user.user_id = conversation.user_id
            WHERE app_user.user_id = p_user_id
              AND app_user.role_code = 'USER'
              AND app_user.status = 'ACTIVE'
              AND app_user.deleted_at IS NULL
              AND message.created_at >= p_from
              AND message.created_at < p_to_exclusive
        ),
        request_usage AS (
            SELECT request.request_id,
                   request.status,
                   request.selected_model_id,
                   request.chat_reserved_credits,
                   usage.settlement_status,
                   usage.is_estimated,
                   usage.credits_consumed
            FROM personal_requests request
            LEFT JOIN ai_orchestration.usage_record usage
              ON usage.request_id = request.request_id
        ),
        model_usage AS (
            SELECT request.selected_model_id AS model_id,
                   model.display_name AS model_name,
                   COUNT(*)::INTEGER AS request_count,
                   COALESCE(SUM(
                       CASE
                           WHEN request.settlement_status = 'SETTLED'
                                AND request.is_estimated = FALSE
                           THEN request.credits_consumed
                           ELSE 0
                       END
                   ), 0)::NUMERIC(20,8) AS confirmed_credits
            FROM request_usage request
            JOIN ai_orchestration.ai_model model
              ON model.model_id = request.selected_model_id
            GROUP BY request.selected_model_id, model.display_name
        ),
        totals AS (
            SELECT (SELECT COUNT(*)::INTEGER FROM personal_messages) AS total_messages,
                   COUNT(*) FILTER (WHERE status = 'COMPLETED')::INTEGER
                       AS completed_requests,
                   COUNT(*) FILTER (WHERE status IN ('FAILED', 'TIMED_OUT'))::INTEGER
                       AS failed_requests,
                   COALESCE(SUM(
                       CASE
                           WHEN settlement_status = 'SETTLED'
                                AND is_estimated = FALSE
                           THEN credits_consumed
                           ELSE 0
                       END
                   ), 0)::NUMERIC(20,8) AS confirmed_credits_consumed,
                   COALESCE(SUM(
                       CASE
                           WHEN status IN ('QUEUED', 'PROCESSING')
                           THEN chat_reserved_credits
                           ELSE 0
                       END
                   ), 0)::NUMERIC(20,8) AS reserved_credits,
                   COALESCE(SUM(
                       CASE
                           WHEN status = 'RECONCILIATION_REQUIRED'
                           THEN chat_reserved_credits
                           WHEN status NOT IN ('QUEUED', 'PROCESSING')
                                AND settlement_status IN ('PENDING', 'RECONCILIATION_REQUIRED')
                           THEN GREATEST(COALESCE(credits_consumed, 0), chat_reserved_credits)
                           WHEN settlement_status = 'SETTLED' AND is_estimated = TRUE
                           THEN credits_consumed
                           ELSE 0
                       END
                   ), 0)::NUMERIC(20,8) AS uncertain_credits
            FROM request_usage
        )
        SELECT (p_from AT TIME ZONE 'UTC')::DATE,
               ((p_to_exclusive - INTERVAL '1 microsecond')
                   AT TIME ZONE 'UTC')::DATE,
               totals.total_messages,
               totals.completed_requests,
               totals.failed_requests,
               totals.confirmed_credits_consumed,
               totals.reserved_credits,
               totals.uncertain_credits,
               COALESCE((
                   SELECT jsonb_agg(
                       jsonb_build_object(
                           'modelId', model_usage.model_id,
                           'modelName', model_usage.model_name,
                           'requestCount', model_usage.request_count,
                           'confirmedCredits', model_usage.confirmed_credits
                       )
                       ORDER BY model_usage.model_name, model_usage.model_id
                   )
                   FROM model_usage
               ), '[]'::JSONB)::TEXT
        FROM totals;
END;
$$;

COMMIT;
