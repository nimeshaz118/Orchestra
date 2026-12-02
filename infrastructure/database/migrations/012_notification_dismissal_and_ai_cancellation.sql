BEGIN;

-- Dismissing a notification hides it from the inbox without erasing its history.
ALTER TABLE ai_orchestration.notification
    ADD COLUMN dismissed_at TIMESTAMPTZ NULL,
    ADD CONSTRAINT ck_notification_dismissed_time
        CHECK (dismissed_at IS NULL OR dismissed_at >= created_at);

CREATE INDEX ix_notification_visible_user_created
    ON ai_orchestration.notification (user_id, created_at DESC)
    WHERE dismissed_at IS NULL;

CREATE INDEX ix_notification_visible_user_unread
    ON ai_orchestration.notification (user_id)
    WHERE dismissed_at IS NULL AND read_at IS NULL;

-- PROCESSING remains the persisted status until cancellation has an outcome.
-- A separate flag lets an in-flight settlement see the user's intent.
ALTER TABLE ai_orchestration.ai_request
    ADD COLUMN cancellation_requested_at TIMESTAMPTZ NULL,
    ADD CONSTRAINT ck_ai_request_cancellation_time
        CHECK (cancellation_requested_at IS NULL
               OR cancellation_requested_at >= requested_at);

CREATE OR REPLACE PROCEDURE ai_orchestration.api_list_notifications(
    IN p_user_id UUID,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
BEGIN
    OPEN p_rows FOR
        SELECT notification_id,
               notification_type,
               title,
               message,
               data::TEXT,
               read_at,
               created_at
        FROM ai_orchestration.notification
        WHERE user_id = p_user_id
          AND dismissed_at IS NULL
        ORDER BY created_at DESC, notification_id DESC;
END;
$$;

COMMIT;
