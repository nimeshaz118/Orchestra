# Database schema

Apply these scripts in order to a new PostgreSQL database before running the API:

1. [`001_initial_schema.sql`](migrations/001_initial_schema.sql) creates the approved baseline.
2. [`002_user_avatar.sql`](migrations/002_user_avatar.sql) ensures the avatar column exists.
3. [`003_api_stored_procedures.sql`](migrations/003_api_stored_procedures.sql) installs the API procedures and creates the preferences table if it is missing.
4. [`004_model_creation_procedure.sql`](migrations/004_model_creation_procedure.sql) installs model creation and model read procedures.
5. [`004_platform_setting_procedures.sql`](migrations/004_platform_setting_procedures.sql) installs the initial platform settings procedures.
6. [`004_provider_read_procedures.sql`](migrations/004_provider_read_procedures.sql) installs provider list/read procedures.
7. [`004_super_admin_feature_flags.sql`](migrations/004_super_admin_feature_flags.sql) installs the Super Admin feature flag listing procedure.
8. [`005_platform_setting_apply_flag.sql`](migrations/005_platform_setting_apply_flag.sql) adds the per-setting apply flag and installs the current platform settings procedures.
9. [`005_provide_health_&_Maintenanace.sql`](migrations/005_provide_health_%26_Maintenanace.sql) installs the operations procedures using the existing settings, audit, and system log tables.
10. [`006_provider_diagnostic_adapters.sql`](migrations/006_provider_diagnostic_adapters.sql) records adapters for existing providers in their JSON configuration.

For an upgrade from the earlier dedicated-table implementation, stop the API before applying `005_provide_health_&_Maintenanace.sql`. The migration moves the latest maintenance state, retry records, and provider checks to the existing tables in one transaction, then drops the superseded tables. Maintenance start and end history is already in the audit log.
11. [`006_routing_policy_delete.sql`](migrations/006_routing_policy_delete.sql) installs the atomic, audited routing policy deletion procedure.
12. [`007_routing_policy_patch_and_deleted_reads.sql`](migrations/007_routing_policy_patch_and_deleted_reads.sql) installs routing policy patch, active read, and deleted-policy listing procedures.
13. [`008_routing_policy_read_shape.sql`](migrations/008_routing_policy_read_shape.sql) aligns all routing-policy procedure result columns with the API reader, including `is_active`.
14. [`009_routing_policy_uniqueness_and_reads.sql`](migrations/009_routing_policy_uniqueness_and_reads.sql) archives older duplicate active definitions (with system audit records), prevents new duplicates, and refreshes the department-list and soft-delete procedures.
15. [`010_routing_policy_delete_feedback.sql`](migrations/010_routing_policy_delete_feedback.sql) makes the soft-delete procedure distinguish successful deletion, an already-deleted policy, and a missing policy.
16. [`011_conversation_chat.sql`](migrations/011_conversation_chat.sql) adds conversation messages and chat request tracking.
17. [`011_credit_summary.sql`](migrations/011_credit_summary.sql) installs the user-scoped credit summary, transaction, and personal usage summary read procedures.
18. [`012_notification_dismissal_and_ai_cancellation.sql`](migrations/012_notification_dismissal_and_ai_cancellation.sql) adds notification dismissal and AI request cancellation tracking, and installs the user-scoped notification inbox read procedure.

19. [`013_usage_timeseries.sql`](migrations/013_usage_timeseries.sql) installs the personal usage time series and usage by model read procedures.

For an existing database with the superseded draft table and procedures, run `005_platform_setting_apply_flag.sql` to remove them; any rows still in the draft table are discarded, while platform setting rows are preserved. Docker Compose runs the current setup scripts when it initializes an empty volume. For an existing database or Docker volume, apply missing scripts in order using pgAdmin or `psql` before starting the updated API. If you already ran the one-off SQL to remove drafts and add `is_applied`, still apply this migration: it safely repeats those schema steps and also updates the stored procedures. Existing settings remain applied; newly created settings default to unapplied.

16. [`011_credit_request_user_accounts_and_review.sql`](migrations/011_credit_request_user_accounts_and_review.sql) adds user-scoped credit accounts and installs the atomic credit-request review/allocation procedure.

Apply this migration after the earlier migrations and before starting the updated API. It does not modify existing account balances or ledger rows.

Add later schema changes as reviewed, numbered SQL files such as `002_change_name.sql`. Apply them in order to each developer's database, then re-scaffold the EF Core context and entities. Keep custom mappings in separate partial files, including `src/backend/Orchestra.DataAccess/OrchestraDbContext.AuthMappings.cs`.

The removed `Database-initial-schema.sql` was an older design and must not be used for new databases.

## Avatar storage

After the baseline, apply `migrations/002_user_avatar.sql` once in pgAdmin. It adds a nullable avatar column and stores the PNG in `ai_orchestration.app_user.avatar_data` as PostgreSQL `bytea`. Apply this script to existing databases before running the updated avatar endpoints. Re-upload older local-file avatars; this migration does not import disk files.

If your database still has the earlier `user_avatar` table, rerun `002_user_avatar.sql`. It fills empty `app_user.avatar_data` values from the legacy table, preserves any images already in `app_user`, and removes the legacy table in the same transaction.

## API procedures

The public and privileged department reads, admin domain list, current profile and session reads, avatar and preference reads, platform settings operations, feature-flag reads, and password change use procedures in `ai_orchestration`. The API batches each read `CALL` with its cursor fetch so both run in the same transaction. The platform settings procedures return `is_applied`; `api_set_platform_setting_applied` applies or revokes one setting by key. The password change receives a new hash from the API and updates the account and revokes its refresh tokens in a single `CALL`.

`GET /api/v1/credits/summary` calls `ai_orchestration.api_get_credit_summary` to return the authenticated user's department quota, account balances, current-period consumption, reset time, and threshold state.

`GET /api/v1/credits/transactions` calls `ai_orchestration.api_list_credit_transactions` to return ledger entries from the user's department credit account, falling back to the organization account when no department account exists.

`GET /api/v1/usage/summary` calls `ai_orchestration.api_get_personal_usage_summary`. It scopes requests through the authenticated user's conversations, includes the selected inclusive UTC date range (up to 366 days), and separates settled non-estimated credits from currently reserved and outcome-uncertain credits.

`GET /api/v1/super-admin/feature-flags` calls `ai_orchestration.api_list_feature_flags`. Configure flags in `ai_orchestration.platform_setting` with a `feature_flag.<key>` key, a JSON boolean `setting_value`, and `is_sensitive = FALSE`. The procedure returns the short key, enabled state, description, and last update timestamp in key order. A database with no matching settings returns `[]`.

`GET /api/v1/notifications` calls `ai_orchestration.api_list_notifications` and returns visible notifications newest first: `PERSONAL` notifications assigned to that user, `DEPARTMENT` notifications assigned to their department, and `GLOBAL` notifications. Read and dismissed status is stored per user in `notification_user_state`, so changing one user's state does not affect other viewers. Apply `migrations/013_notification_scopes_and_user_state.sql` after `012_notification_dismissal_and_ai_cancellation.sql` to migrate existing personal notifications and install the scoped read procedure.

## Sprint 5 planning

Apply all migration files in filename order, including 011_credit_request_user_accounts_and_review.sql
and both 013 scripts. Apply [014_planned_attempt.sql](migrations/014_planned_attempt.sql) once before
starting the updated API. Historical rows retain null planning metadata. New attempts store the
policy digest, price reference, version and rates so later catalog changes cannot change a bill.
