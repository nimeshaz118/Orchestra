\set ON_ERROR_STOP on

SELECT user_id AS demo_user_id
FROM ai_orchestration.app_user
WHERE LOWER(email) = LOWER(:'demo_email')
  AND status = 'ACTIVE'
  AND deleted_at IS NULL
\gset

BEGIN;

INSERT INTO ai_orchestration.notification (
    user_id,
    notification_type,
    title,
    message,
    data,
    deduplication_key,
    read_at,
    created_at
)
SELECT
    :'demo_user_id'::UUID,
    sample.notification_type,
    sample.title,
    sample.message,
    sample.data,
    :'demo_user_id' || ':demo:' || sample.deduplication_suffix,
    sample.read_at,
    sample.created_at
FROM (
    VALUES
        (
            'AI_REQUEST_COMPLETED',
            'Your analysis is ready',
            'The quarterly performance analysis has completed successfully.',
            '{"requestId":"demo-request-completed","status":"COMPLETED"}'::JSONB,
            'request-completed',
            NULL::TIMESTAMPTZ,
            NOW() - INTERVAL '15 minutes'
        ),
        (
            'AI_REQUEST_FAILED',
            'Analysis needs attention',
            'The market trends analysis could not be completed. You can review the request and try again.',
            '{"requestId":"demo-request-failed","status":"FAILED"}'::JSONB,
            'request-failed',
            NOW() - INTERVAL '55 minutes',
            NOW() - INTERVAL '1 hour'
        ),
        (
            'CREDIT_THRESHOLD_REACHED',
            'Credit balance is running low',
            'Your available AI credits are below the notification threshold.',
            '{"remainingCredits":12,"threshold":20}'::JSONB,
            'credit-threshold',
            NULL::TIMESTAMPTZ,
            NOW() - INTERVAL '3 hours'
        ),
        (
            'AI_REQUEST_CANCELLED',
            'Request cancelled',
            'The draft proposal request was cancelled before it started processing.',
            '{"requestId":"demo-request-cancelled","status":"CANCELLED"}'::JSONB,
            'request-cancelled',
            NULL::TIMESTAMPTZ,
            NOW() - INTERVAL '1 day'
        )
) AS sample(
    notification_type,
    title,
    message,
    data,
    deduplication_suffix,
    read_at,
    created_at
)
ON CONFLICT (deduplication_key) DO NOTHING;

COMMIT;
