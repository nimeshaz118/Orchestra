BEGIN;

CREATE OR REPLACE PROCEDURE ai_orchestration.api_get_personal_usage_timeseries(
    IN p_user_id UUID,
    IN p_from TIMESTAMPTZ,
    IN p_to_exclusive TIMESTAMPTZ,
    IN p_interval TEXT,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
BEGIN
    OPEN p_rows FOR
        SELECT date_trunc(p_interval, request.requested_at AT TIME ZONE 'UTC')::DATE AS period_start,
               COUNT(*)::INTEGER AS request_count,
               COALESCE(SUM(usage.credits_consumed), 0) AS confirmed_credits_consumed
        FROM ai_orchestration.ai_request request
        JOIN ai_orchestration.conversation conversation
          ON conversation.conversation_id = request.conversation_id
        JOIN ai_orchestration.app_user app_user
          ON app_user.user_id = conversation.user_id
        LEFT JOIN ai_orchestration.usage_record usage
          ON usage.request_id = request.request_id
         AND usage.settlement_status = 'SETTLED'
         AND usage.is_estimated = FALSE
        WHERE app_user.user_id = p_user_id
          AND app_user.role_code = 'USER'
          AND app_user.status = 'ACTIVE'
          AND app_user.deleted_at IS NULL
          AND request.requested_at >= p_from
          AND request.requested_at < p_to_exclusive
        GROUP BY period_start
        ORDER BY period_start;
END;
$$;

CREATE OR REPLACE PROCEDURE ai_orchestration.api_get_personal_usage_by_model(
    IN p_user_id UUID,
    IN p_from TIMESTAMPTZ,
    IN p_to_exclusive TIMESTAMPTZ,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
BEGIN
    OPEN p_rows FOR
        SELECT model.model_id,
               model.display_name,
               COUNT(*)::INTEGER AS request_count,
               SUM(usage.input_tokens) AS input_tokens,
               SUM(usage.output_tokens) AS output_tokens,
               SUM(usage.credits_consumed) AS confirmed_credits_consumed
        FROM ai_orchestration.ai_request request
        JOIN ai_orchestration.conversation conversation
          ON conversation.conversation_id = request.conversation_id
        JOIN ai_orchestration.app_user app_user
          ON app_user.user_id = conversation.user_id
        JOIN ai_orchestration.ai_model model
          ON model.model_id = request.selected_model_id
        JOIN ai_orchestration.usage_record usage
          ON usage.request_id = request.request_id
         AND usage.settlement_status = 'SETTLED'
         AND usage.is_estimated = FALSE
        WHERE app_user.user_id = p_user_id
          AND app_user.role_code = 'USER'
          AND app_user.status = 'ACTIVE'
          AND app_user.deleted_at IS NULL
          AND request.requested_at >= p_from
          AND request.requested_at < p_to_exclusive
        GROUP BY model.model_id, model.display_name;
END;
$$;

COMMIT;
