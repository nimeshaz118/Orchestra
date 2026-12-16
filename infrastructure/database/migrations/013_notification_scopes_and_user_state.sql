BEGIN;

ALTER TABLE ai_orchestration.notification
    ADD COLUMN scope_type VARCHAR(20) NOT NULL DEFAULT 'PERSONAL',
    ADD COLUMN department_id UUID NULL
        REFERENCES ai_orchestration.department(department_id);

ALTER TABLE ai_orchestration.notification
    ALTER COLUMN user_id DROP NOT NULL,
    ADD CONSTRAINT ck_notification_scope_target CHECK (
        (scope_type = 'PERSONAL' AND user_id IS NOT NULL AND department_id IS NULL)
        OR (scope_type = 'DEPARTMENT' AND user_id IS NULL AND department_id IS NOT NULL)
        OR (scope_type = 'GLOBAL' AND user_id IS NULL AND department_id IS NULL)
    );

CREATE TABLE ai_orchestration.notification_user_state (
    notification_id UUID NOT NULL
        REFERENCES ai_orchestration.notification(notification_id) ON DELETE CASCADE,
    user_id UUID NOT NULL
        REFERENCES ai_orchestration.app_user(user_id) ON DELETE CASCADE,
    read_at TIMESTAMPTZ NULL,
    dismissed_at TIMESTAMPTZ NULL,
    CONSTRAINT notification_user_state_pkey PRIMARY KEY (notification_id, user_id)
);

INSERT INTO ai_orchestration.notification_user_state (
    notification_id, user_id, read_at, dismissed_at
)
SELECT notification_id, user_id, read_at, dismissed_at
FROM ai_orchestration.notification
WHERE user_id IS NOT NULL
  AND (read_at IS NOT NULL OR dismissed_at IS NOT NULL);

DROP INDEX IF EXISTS ai_orchestration.ix_notification_user_unread;
DROP INDEX IF EXISTS ai_orchestration.ix_notification_visible_user_created;
DROP INDEX IF EXISTS ai_orchestration.ix_notification_visible_user_unread;

ALTER TABLE ai_orchestration.notification
    DROP CONSTRAINT IF EXISTS ck_notification_read_time,
    DROP CONSTRAINT IF EXISTS ck_notification_dismissed_time,
    DROP COLUMN read_at,
    DROP COLUMN dismissed_at;

CREATE INDEX ix_notification_personal_user_created
    ON ai_orchestration.notification (user_id, created_at DESC)
    WHERE scope_type = 'PERSONAL';

CREATE INDEX ix_notification_department_created
    ON ai_orchestration.notification (department_id, created_at DESC)
    WHERE scope_type = 'DEPARTMENT';

CREATE INDEX ix_notification_global_created
    ON ai_orchestration.notification (created_at DESC)
    WHERE scope_type = 'GLOBAL';

CREATE INDEX ix_notification_user_state_user_notification
    ON ai_orchestration.notification_user_state (user_id, notification_id);

CREATE OR REPLACE PROCEDURE ai_orchestration.api_list_notifications(
    IN p_user_id UUID,
    IN p_rows REFCURSOR
)
LANGUAGE plpgsql AS $$
BEGIN
    OPEN p_rows FOR
        SELECT notification.notification_id,
               notification.notification_type,
               notification.title,
               notification.message,
               notification.data::TEXT,
               notification.scope_type,
               notification.department_id,
               user_state.read_at,
               notification.created_at
        FROM ai_orchestration.notification AS notification
        JOIN ai_orchestration.app_user AS app_user
          ON app_user.user_id = p_user_id
        LEFT JOIN ai_orchestration.notification_user_state AS user_state
          ON user_state.notification_id = notification.notification_id
         AND user_state.user_id = p_user_id
        WHERE user_state.dismissed_at IS NULL
          AND (
              (notification.scope_type = 'PERSONAL'
                  AND notification.user_id = p_user_id)
              OR (notification.scope_type = 'DEPARTMENT'
                  AND notification.department_id = app_user.department_id)
              OR notification.scope_type = 'GLOBAL'
          )
        ORDER BY notification.created_at DESC, notification.notification_id DESC;
END;
$$;

COMMIT;
