-- Existing attempts retain NULL planning metadata. New plans freeze their rate at reservation.
BEGIN;
ALTER TABLE ai_orchestration.request_routing_attempt
    ADD COLUMN policy_version char(64),
    ADD COLUMN pricing_id uuid REFERENCES ai_orchestration.model_pricing(pricing_id),
    ADD COLUMN pricing_version integer,
    ADD COLUMN input_usd_per_million numeric(20,8),
    ADD COLUMN output_usd_per_million numeric(20,8),
    ADD CONSTRAINT ck_attempt_plan CHECK (
        (policy_version IS NULL AND pricing_id IS NULL AND pricing_version IS NULL AND
         input_usd_per_million IS NULL AND output_usd_per_million IS NULL)
        OR (policy_version IS NOT NULL AND pricing_id IS NOT NULL AND
            pricing_version IS NOT NULL AND pricing_version > 0 AND
            input_usd_per_million IS NOT NULL AND input_usd_per_million >= 0 AND
            output_usd_per_million IS NOT NULL AND output_usd_per_million >= 0)
    );
COMMIT;
