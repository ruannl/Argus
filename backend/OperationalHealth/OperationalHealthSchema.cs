using argus.Server.Data;

namespace argus.Server.OperationalHealth;

/// <summary>
/// Additive telemetry schema installed by the existing non-superuser migrator
/// acting as the application owner, inside a namespace the database
/// administrator created and assigned to that owner beforehand.
/// </summary>
public static class OperationalHealthSchema
{
    public static string InstallScript(string schema)
    {
        string identifier = OperationalHealthNames.ValidateIdentifier(schema, "telemetry schema");
        string runtime = OperationalHealthNames.ValidateIdentifier(DatabaseIsolationContract.RuntimeRole, "runtime role");

        return """
            CREATE TABLE IF NOT EXISTS __SCHEMA__.schema_version (
                version integer PRIMARY KEY,
                installed_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.deployment (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                deployment_ref text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.inventory (
                generation bigint PRIMARY KEY,
                effective_from timestamptz NOT NULL,
                effective_to timestamptz,
                expected jsonb NOT NULL,
                created_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.source_state (
                service text NOT NULL,
                instance_ref text NOT NULL,
                active_generation bigint,
                active_epoch uuid,
                active_proof_hash text,
                active_since timestamptz,
                last_issued_generation bigint,
                active_sequence bigint,
                last_observed_at timestamptz,
                updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                PRIMARY KEY (service, instance_ref)
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.launch_reservation (
                service text NOT NULL,
                instance_ref text NOT NULL,
                generation bigint NOT NULL,
                epoch uuid NOT NULL,
                proof_hash text NOT NULL,
                predecessor_generation bigint,
                predecessor_epoch uuid,
                issued_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                expires_at timestamptz NOT NULL,
                consumed_at timestamptz,
                superseded_at timestamptz,
                PRIMARY KEY (service, instance_ref, generation)
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.clock_state (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                fence timestamptz,
                incident boolean NOT NULL DEFAULT false,
                incident_at timestamptz,
                incident_reason text,
                last_validated_at timestamptz,
                last_monotonic_ms bigint,
                last_guard_id text,
                coverage_floor timestamptz,
                updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.clock_guard (
                guard_id text PRIMARY KEY,
                first_host_utc timestamptz NOT NULL,
                first_monotonic_ms bigint NOT NULL,
                last_host_utc timestamptz NOT NULL,
                last_monotonic_ms bigint NOT NULL,
                last_validated_at timestamptz,
                qualified boolean NOT NULL DEFAULT false,
                updated_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            -- Only a sample issued and consumed inside this same short transaction
            -- can authorize time-dependent work. The runtime cannot supply DB UTC.
            CREATE TABLE IF NOT EXISTS __SCHEMA__.clock_sample (
                singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
                transaction_id xid8 NOT NULL,
                db_utc timestamptz NOT NULL,
                sampled_at timestamptz NOT NULL,
                host_before timestamptz NOT NULL,
                monotonic_before bigint NOT NULL
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.handoff (
                service text NOT NULL,
                instance_ref text NOT NULL,
                generation bigint NOT NULL,
                starts_at timestamptz NOT NULL,
                ends_at timestamptz NOT NULL,
                PRIMARY KEY (service, instance_ref, generation)
            );

            -- The previous catalog kept the launch receipt but not a separate
            -- interval. Preserve its evidence before retiring old verifiers.
            INSERT INTO __SCHEMA__.handoff (service, instance_ref, generation, starts_at, ends_at)
            SELECT service, instance_ref, generation, issued_at, least(expires_at, superseded_at, consumed_at)
              FROM __SCHEMA__.launch_reservation
             WHERE predecessor_generation IS NOT NULL
            ON CONFLICT DO NOTHING;
            DELETE FROM __SCHEMA__.launch_reservation r USING __SCHEMA__.source_state s
             WHERE r.service = s.service AND r.instance_ref = s.instance_ref
               AND r.generation IS DISTINCT FROM s.active_generation
               AND r.generation IS DISTINCT FROM s.last_issued_generation;

            CREATE TABLE IF NOT EXISTS __SCHEMA__.clock_resume (
                guard_id text PRIMARY KEY,
                first_host_utc timestamptz NOT NULL,
                first_monotonic_ms bigint NOT NULL,
                first_db_utc timestamptz NOT NULL,
                created_at timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.coverage_slice (
                slice_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
                service text NOT NULL,
                instance_ref text NOT NULL,
                epoch uuid NOT NULL,
                sequence bigint NOT NULL,
                slice_start timestamptz NOT NULL,
                slice_end timestamptz NOT NULL,
                event_count integer NOT NULL CHECK (event_count >= 0),
                disposition text NOT NULL CHECK (disposition IN ('complete', 'partial')),
                payload_hash text NOT NULL,
                received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                UNIQUE (service, instance_ref, epoch, sequence)
            );

            CREATE TABLE IF NOT EXISTS __SCHEMA__.observation (
                observation_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                slice_id uuid NOT NULL REFERENCES __SCHEMA__.coverage_slice (slice_id) ON DELETE CASCADE,
                service text NOT NULL,
                instance_ref text NOT NULL,
                boundary text NOT NULL,
                operation text NOT NULL,
                outcome text NOT NULL,
                status integer,
                duration_ms integer CHECK (duration_ms IS NULL OR duration_ms >= 0),
                failure_category text,
                correlation_ref text,
                observed_at timestamptz NOT NULL,
                customer_ref uuid
            );

            -- Additive migration for schemas installed before customer references
            -- became available on failure records. Aggregate operation rows never
            -- carry this value.
            ALTER TABLE __SCHEMA__.observation ADD COLUMN IF NOT EXISTS customer_ref uuid;

            CREATE TABLE IF NOT EXISTS __SCHEMA__.producer_clock (
                service text NOT NULL,
                instance_ref text NOT NULL,
                epoch uuid NOT NULL,
                last_observed_at timestamptz,
                interrupted boolean NOT NULL DEFAULT false,
                updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                PRIMARY KEY (service, instance_ref, epoch)
            );

            CREATE INDEX IF NOT EXISTS observation_observed_at_idx
                ON __SCHEMA__.observation (observed_at);
            CREATE INDEX IF NOT EXISTS observation_service_operation_idx
                ON __SCHEMA__.observation (service, operation, observed_at);

            CREATE OR REPLACE VIEW __SCHEMA__.source_status AS
            SELECT service, instance_ref, active_generation, active_epoch, active_since,
                   last_observed_at, updated_at
              FROM __SCHEMA__.source_state;

            CREATE OR REPLACE VIEW __SCHEMA__.coverage_status AS
            SELECT slice_id, service, instance_ref, epoch, sequence, slice_start, slice_end,
                   event_count, disposition, received_at
              FROM __SCHEMA__.coverage_slice;

            CREATE OR REPLACE VIEW __SCHEMA__.producer_status AS
            SELECT service, instance_ref, epoch, last_observed_at, interrupted, updated_at
              FROM __SCHEMA__.producer_clock;

            CREATE OR REPLACE VIEW __SCHEMA__.pending_status AS
            SELECT service, instance_ref, generation, predecessor_generation, expires_at, issued_at
              FROM __SCHEMA__.launch_reservation
             WHERE consumed_at IS NULL AND superseded_at IS NULL;

            CREATE OR REPLACE VIEW __SCHEMA__.runtime_status AS
            SELECT d.deployment_ref,
                   (SELECT CASE WHEN count(*) = 1 THEN min(version) END FROM __SCHEMA__.schema_version) AS schema_version
              FROM __SCHEMA__.deployment AS d
             WHERE d.singleton;

            DROP FUNCTION IF EXISTS __SCHEMA__.oh_clock_check(text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_clock_check(text, text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_activate(text, text, bigint, uuid, text, text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_append_batch(text, text, uuid, text, bigint, timestamptz, timestamptz, integer, text, text, jsonb, text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_reap(text, timestamptz, bigint, integer);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_apply_inventory(bigint, timestamptz, timestamptz, jsonb);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_reserve_launch(text, text, uuid, text, integer);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_reserve_launch(text, text, text, uuid, text, integer);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_resume_clock(text, timestamptz, bigint);

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_sample_clock(
                p_deployment text, p_service text, p_instance text, p_host_utc timestamptz, p_monotonic_ms bigint)
            RETURNS boolean
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_db timestamptz;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status
                                WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN false;
                END IF;
                -- The first call waits for both locks, in producer-before-clock
                -- order. The second call brackets only the actual DB sample.
                IF p_service IS NOT NULL AND p_instance IS NOT NULL THEN
                    PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended('__SCHEMA__.clock', 0));
                -- Keep a newly added foreign key from redirecting control-row
                -- deletes outside telemetry, including during requalification.
                LOCK TABLE __SCHEMA__.clock_sample, __SCHEMA__.clock_guard,
                           __SCHEMA__.clock_resume, __SCHEMA__.launch_reservation IN ROW EXCLUSIVE MODE;
                IF EXISTS (SELECT FROM pg_constraint WHERE contype = 'f' AND confrelid IN
                           ('__SCHEMA__.clock_sample'::regclass, '__SCHEMA__.clock_guard'::regclass,
                            '__SCHEMA__.clock_resume'::regclass, '__SCHEMA__.launch_reservation'::regclass)) THEN
                    RETURN false;
                END IF;
                PERFORM 1 FROM __SCHEMA__.clock_state WHERE singleton FOR UPDATE;
                IF p_host_utc IS NULL THEN
                    RETURN true;
                END IF;
                v_db := clock_timestamp();
                INSERT INTO __SCHEMA__.clock_sample
                    (transaction_id, db_utc, sampled_at, host_before, monotonic_before)
                VALUES (pg_current_xact_id(), v_db, clock_timestamp(), p_host_utc, p_monotonic_ms)
                ON CONFLICT (singleton) DO UPDATE SET
                    transaction_id = excluded.transaction_id, db_utc = excluded.db_utc,
                    sampled_at = excluded.sampled_at, host_before = excluded.host_before,
                    monotonic_before = excluded.monotonic_before;
                RETURN true;
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_take_sample(p_host_utc timestamptz, p_monotonic_ms bigint)
            RETURNS __SCHEMA__.clock_sample
            LANGUAGE plpgsql
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_sample __SCHEMA__.clock_sample%ROWTYPE;
                v_elapsed bigint;
            BEGIN
                DELETE FROM __SCHEMA__.clock_sample WHERE transaction_id = pg_current_xact_id()
                 RETURNING * INTO v_sample;
                IF NOT FOUND OR p_host_utc IS NULL OR p_monotonic_ms IS NULL THEN
                    RETURN NULL;
                END IF;
                v_elapsed := p_monotonic_ms - v_sample.monotonic_before;
                IF v_elapsed NOT BETWEEN 0 AND 2000 OR p_host_utc < v_sample.host_before
                   OR abs(extract(epoch FROM (p_host_utc - v_sample.host_before)) * 1000 - v_elapsed) > 100
                   OR abs(extract(epoch FROM (clock_timestamp() - v_sample.sampled_at))) > 2 THEN
                    RETURN NULL;
                END IF;
                RETURN v_sample;
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_clock_check(
                p_deployment text,
                p_guard text,
                p_host_utc timestamptz,
                p_monotonic_ms bigint,
                p_deadline timestamptz DEFAULT NULL)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_db timestamptz;
                v_state __SCHEMA__.clock_state%ROWTYPE;
                v_guard __SCHEMA__.clock_guard%ROWTYPE;
                v_sample __SCHEMA__.clock_sample%ROWTYPE;
                v_fence timestamptz;
                v_reason text;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'deployment_mismatch');
                END IF;
                IF p_guard IS NULL OR length(p_guard) = 0 OR p_host_utc IS NULL OR p_monotonic_ms IS NULL THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'invalid', 'db_utc', clock_timestamp());
                END IF;

                v_sample := __SCHEMA__.oh_take_sample(p_host_utc, p_monotonic_ms);
                IF v_sample.db_utc IS NULL THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'invalid_bracket');
                END IF;
                v_db := v_sample.db_utc;
                SELECT * INTO v_state FROM __SCHEMA__.clock_state WHERE singleton FOR UPDATE;

                IF v_state.incident THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'incident',
                                              'fence', v_state.fence, 'db_utc', v_db);
                END IF;

                IF v_state.fence IS NOT NULL AND v_db < v_state.fence THEN
                    v_reason := 'backward';
                ELSIF v_db < v_sample.host_before - interval '2 seconds' OR v_db > p_host_utc + interval '2 seconds' THEN
                    v_reason := 'disagreement';
                END IF;

                SELECT * INTO v_guard FROM __SCHEMA__.clock_guard
                 WHERE guard_id = p_guard FOR UPDATE;

                IF v_reason IS NULL AND v_guard.guard_id IS NOT NULL
                   AND v_guard.last_validated_at IS NOT NULL
                   AND v_guard.last_monotonic_ms IS NOT NULL
                   AND p_monotonic_ms >= v_guard.last_monotonic_ms
                   AND v_db > v_guard.last_validated_at
                       + ((p_monotonic_ms - v_guard.last_monotonic_ms) * interval '1 millisecond')
                       + interval '2 seconds' THEN
                    v_reason := 'forward';
                END IF;

                IF v_reason IS NOT NULL THEN
                    -- Discard confirmations from any older incident under the
                    -- clock lock. The faulty wall time is not a recovery floor.
                    DELETE FROM __SCHEMA__.clock_resume;
                    INSERT INTO __SCHEMA__.clock_state (singleton) VALUES (true) ON CONFLICT DO NOTHING;
                    UPDATE __SCHEMA__.clock_state
                       SET incident = true,
                           incident_at = clock_timestamp(),
                           incident_reason = v_reason,
                           updated_at = clock_timestamp()
                     WHERE singleton = true;
                    RETURN jsonb_build_object('allowed', false, 'reason', v_reason,
                                              'fence', v_state.fence, 'db_utc', v_db);
                END IF;

                IF p_deadline IS NOT NULL AND p_deadline <= v_db THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'expired', 'db_utc', v_db);
                END IF;
                INSERT INTO __SCHEMA__.clock_state (singleton) VALUES (true) ON CONFLICT DO NOTHING;
                IF v_guard.guard_id IS NULL THEN
                    INSERT INTO __SCHEMA__.clock_guard
                        (guard_id, first_host_utc, first_monotonic_ms,
                         last_host_utc, last_monotonic_ms, last_validated_at, qualified)
                    VALUES (p_guard, p_host_utc, p_monotonic_ms, p_host_utc, p_monotonic_ms, v_db, false);
                    RETURN jsonb_build_object('allowed', false, 'reason', 'qualifying',
                                              'fence', v_state.fence, 'db_utc', v_db);
                END IF;

                IF NOT v_guard.qualified THEN
                    IF v_sample.monotonic_before - v_guard.first_monotonic_ms BETWEEN 1000 AND 5000
                       AND v_guard.last_validated_at IS NOT NULL AND v_db >= v_guard.last_validated_at
                       AND p_host_utc >= v_guard.first_host_utc
                       AND abs(extract(epoch FROM (p_host_utc - v_guard.first_host_utc)) * 1000
                               - (p_monotonic_ms - v_guard.first_monotonic_ms)) <= 2000
                       AND abs(extract(epoch FROM (v_db - v_guard.last_validated_at)) * 1000
                               - (p_monotonic_ms - v_guard.first_monotonic_ms)) <= 2000 THEN
                        UPDATE __SCHEMA__.clock_guard
                           SET qualified = true,
                               last_host_utc = p_host_utc,
                               last_monotonic_ms = p_monotonic_ms,
                               last_validated_at = v_db,
                               updated_at = clock_timestamp()
                         WHERE guard_id = p_guard;
                    ELSIF p_monotonic_ms - v_guard.first_monotonic_ms > 5000
                       OR v_guard.last_validated_at IS NULL OR v_db < v_guard.last_validated_at THEN
                        UPDATE __SCHEMA__.clock_guard
                           SET first_host_utc = p_host_utc,
                               first_monotonic_ms = p_monotonic_ms,
                               last_host_utc = p_host_utc,
                               last_monotonic_ms = p_monotonic_ms,
                               last_validated_at = v_db,
                               updated_at = clock_timestamp()
                         WHERE guard_id = p_guard;
                        RETURN jsonb_build_object('allowed', false, 'reason', 'qualifying',
                                                  'fence', v_state.fence, 'db_utc', v_db);
                    ELSE
                        RETURN jsonb_build_object('allowed', false, 'reason', 'qualifying',
                                                  'fence', v_state.fence, 'db_utc', v_db);
                    END IF;
                ELSE
                    IF p_monotonic_ms < v_guard.last_monotonic_ms THEN
                        RETURN jsonb_build_object('allowed', false, 'reason', 'invalid_bracket');
                    END IF;
                    UPDATE __SCHEMA__.clock_guard
                       SET last_host_utc = p_host_utc,
                           last_monotonic_ms = p_monotonic_ms,
                           last_validated_at = v_db,
                           updated_at = clock_timestamp()
                     WHERE guard_id = p_guard;
                END IF;

                v_fence := greatest(coalesce(v_state.fence, v_db), v_db);
                UPDATE __SCHEMA__.clock_state
                   SET fence = v_fence,
                       last_validated_at = v_db,
                       last_monotonic_ms = p_monotonic_ms,
                       last_guard_id = p_guard,
                       updated_at = clock_timestamp()
                 WHERE singleton = true;

                RETURN jsonb_build_object('allowed', true, 'reason', 'ok',
                                          'fence', v_fence, 'db_utc', v_db,
                                          'cutoff', v_fence - interval '168 hours');
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_activate(
                p_deployment text,
                p_service text,
                p_instance text,
                p_generation bigint,
                p_epoch uuid,
                p_proof_hash text,
                p_guard text,
                p_host_utc timestamptz,
                p_monotonic_ms bigint)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_reservation __SCHEMA__.launch_reservation%ROWTYPE;
                v_state __SCHEMA__.source_state%ROWTYPE;
                v_clock jsonb;
                v_db timestamptz;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', 'deployment_mismatch');
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));

                SELECT * INTO v_reservation FROM __SCHEMA__.launch_reservation
                 WHERE service = p_service AND instance_ref = p_instance AND generation = p_generation
                 FOR UPDATE;
                IF NOT FOUND THEN
                    IF EXISTS (SELECT FROM __SCHEMA__.source_state
                                WHERE service = p_service AND instance_ref = p_instance AND last_issued_generation > p_generation) THEN
                        RETURN jsonb_build_object('status', 'rejected', 'reason', 'superseded_reservation');
                    END IF;
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'no_reservation');
                END IF;
                IF v_reservation.proof_hash IS DISTINCT FROM p_proof_hash THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'proof');
                END IF;
                IF v_reservation.epoch IS DISTINCT FROM p_epoch THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'epoch');
                END IF;
                IF v_reservation.superseded_at IS NOT NULL THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'superseded_reservation');
                END IF;

                SELECT * INTO v_state FROM __SCHEMA__.source_state
                 WHERE service = p_service AND instance_ref = p_instance FOR UPDATE;

                IF v_reservation.consumed_at IS NOT NULL THEN
                    IF v_state.active_generation IS DISTINCT FROM p_generation
                       OR v_state.active_epoch IS DISTINCT FROM p_epoch
                       OR v_state.active_proof_hash IS DISTINCT FROM p_proof_hash THEN
                        RETURN jsonb_build_object('status', 'rejected', 'reason', 'not_pending');
                    END IF;
                ELSIF v_state.last_issued_generation IS DISTINCT FROM p_generation THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_generation');
                ELSIF v_reservation.predecessor_generation IS DISTINCT FROM v_state.active_generation
                      OR v_reservation.predecessor_epoch IS DISTINCT FROM v_state.active_epoch THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_predecessor');
                END IF;

                v_clock := __SCHEMA__.oh_clock_check(p_deployment, p_guard, p_host_utc, p_monotonic_ms, v_reservation.expires_at);
                IF NOT coalesce((v_clock -> 'allowed')::boolean, false) THEN
                    IF v_clock ->> 'reason' = 'expired' THEN
                        RETURN jsonb_build_object('status', 'rejected', 'reason', 'expired');
                    END IF;
                    RETURN jsonb_build_object('status', 'unavailable',
                                              'reason', coalesce(v_clock ->> 'reason', 'clock'));
                END IF;
                v_db := (v_clock ->> 'db_utc')::timestamptz;
                IF v_db < v_reservation.issued_at THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'not_yet_issued');
                END IF;
                IF v_reservation.consumed_at IS NOT NULL THEN
                    RETURN jsonb_build_object('status', 'active', 'generation', p_generation, 'epoch', p_epoch);
                END IF;

                DELETE FROM __SCHEMA__.launch_reservation
                 WHERE service = p_service AND instance_ref = p_instance AND generation < p_generation;
                UPDATE __SCHEMA__.handoff SET ends_at = least(ends_at, v_db)
                 WHERE service = p_service AND instance_ref = p_instance AND generation = p_generation;
                UPDATE __SCHEMA__.launch_reservation
                   SET consumed_at = v_db
                 WHERE service = p_service AND instance_ref = p_instance AND generation = p_generation;
                UPDATE __SCHEMA__.source_state
                   SET active_generation = p_generation,
                       active_epoch = p_epoch,
                       active_proof_hash = p_proof_hash,
                       active_since = v_db,
                       active_sequence = -1,
                       updated_at = clock_timestamp()
                 WHERE service = p_service AND instance_ref = p_instance;

                RETURN jsonb_build_object('status', 'active',
                                          'generation', p_generation, 'epoch', p_epoch);
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_append_batch(
                p_deployment text,
                p_service text,
                p_instance text,
                p_epoch uuid,
                p_proof_hash text,
                p_sequence bigint,
                p_slice_start timestamptz,
                p_slice_end timestamptz,
                p_count integer,
                p_disposition text,
                p_payload_hash text,
                p_observations jsonb,
                p_guard text,
                p_host_utc timestamptz,
                p_monotonic_ms bigint)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_state __SCHEMA__.source_state%ROWTYPE;
                v_existing __SCHEMA__.coverage_slice%ROWTYPE;
                v_clock jsonb;
                v_slice_id uuid;
                v_disposition text;
                v_last_observed timestamptz;
                v_interrupted boolean;
                v_regression boolean := false;
                v_cutoff timestamptz;
                v_db timestamptz;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', 'deployment_mismatch');
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));

                SELECT * INTO v_state FROM __SCHEMA__.source_state
                 WHERE service = p_service AND instance_ref = p_instance FOR UPDATE;
                IF NOT FOUND OR v_state.active_epoch IS NULL OR v_state.active_proof_hash IS NULL
                   OR v_state.active_epoch IS DISTINCT FROM p_epoch
                   OR v_state.active_proof_hash IS DISTINCT FROM p_proof_hash THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'not_active');
                END IF;

                IF p_sequence < 0 OR p_count < 0 OR p_count > 1000
                   OR p_slice_end <= p_slice_start
                   OR p_slice_end > p_slice_start + interval '5 minutes'
                   OR p_disposition NOT IN ('complete', 'partial') THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid');
                END IF;
                IF jsonb_typeof(p_observations) <> 'array'
                   OR jsonb_array_length(p_observations) <> p_count THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'count_mismatch');
                END IF;
                IF EXISTS (
                    SELECT 1
                      FROM jsonb_to_recordset(p_observations) AS x(
                          boundary text, operation text, outcome text, status integer,
                          duration_ms integer, failure_category text, correlation_ref text,
                          customer_ref uuid, observed_at timestamptz)
                     WHERE x.boundary IS NULL
                        OR x.boundary NOT IN ('frontend_operation', 'frontend_call', 'backend_rest',
                                               'http_probe', 'database_probe', 'import_milestone', 'frontend_diagnostic')
                        OR x.outcome IS NULL
                        OR x.outcome NOT IN ('success', 'expected_refusal', 'system_failure',
                                             'cancelled', 'unknown_completion')
                        OR x.operation IS NULL OR length(x.operation) = 0
                        OR (x.customer_ref IS NOT NULL AND x.outcome IS DISTINCT FROM 'system_failure')
                        OR x.observed_at IS NULL
                        OR x.observed_at < p_slice_start
                        OR x.observed_at >= p_slice_end
                        OR (x.duration_ms IS NOT NULL AND x.duration_ms < 0)) THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_observation');
                END IF;

                SELECT * INTO v_existing FROM __SCHEMA__.coverage_slice
                 WHERE service = p_service AND instance_ref = p_instance
                   AND epoch = p_epoch AND sequence = p_sequence;
                IF FOUND THEN
                    IF v_existing.payload_hash = p_payload_hash THEN
                        RETURN jsonb_build_object('status', 'duplicate');
                    END IF;
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'conflict');
                END IF;

                IF v_state.active_sequence IS NOT NULL AND p_sequence <= v_state.active_sequence THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_sequence');
                END IF;

                v_clock := __SCHEMA__.oh_clock_check(p_deployment, p_guard, p_host_utc, p_monotonic_ms, null);
                IF NOT coalesce((v_clock -> 'allowed')::boolean, false) THEN
                    RETURN jsonb_build_object('status', 'unavailable',
                                              'reason', coalesce(v_clock ->> 'reason', 'clock'));
                END IF;
                v_cutoff := (v_clock ->> 'cutoff')::timestamptz;
                v_db := (v_clock ->> 'db_utc')::timestamptz;
                IF p_slice_start < v_cutoff OR p_slice_end > v_db THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'outside_retention');
                END IF;
                IF p_slice_start < v_state.active_since THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'before_activation');
                END IF;

                IF EXISTS (
                    SELECT 1 FROM __SCHEMA__.clock_state
                     WHERE singleton = true
                       AND coverage_floor IS NOT NULL
                       AND p_slice_start < coverage_floor) THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_slice');
                END IF;

                INSERT INTO __SCHEMA__.producer_clock (service, instance_ref, epoch)
                VALUES (p_service, p_instance, p_epoch)
                ON CONFLICT (service, instance_ref, epoch) DO NOTHING;
                SELECT last_observed_at, interrupted
                  INTO v_last_observed, v_interrupted
                  FROM __SCHEMA__.producer_clock
                 WHERE service = p_service AND instance_ref = p_instance AND epoch = p_epoch
                 FOR UPDATE;

                v_disposition := CASE WHEN p_sequence > greatest(v_state.active_sequence, 0) + 1
                                      THEN 'partial' ELSE p_disposition END;
                IF v_last_observed IS NOT NULL AND p_slice_start < v_last_observed THEN
                    -- Retain the interruption receipt, never replay observations
                    -- into an interval whose watermark was already sealed.
                    v_regression := true;
                    v_disposition := 'partial';
                    v_interrupted := true;
                END IF;

                INSERT INTO __SCHEMA__.coverage_slice
                    (service, instance_ref, epoch, sequence, slice_start, slice_end,
                     event_count, disposition, payload_hash)
                VALUES
                    (p_service, p_instance, p_epoch, p_sequence, p_slice_start, p_slice_end,
                     CASE WHEN v_regression THEN 0 ELSE p_count END, v_disposition, p_payload_hash)
                RETURNING slice_id INTO v_slice_id;

                INSERT INTO __SCHEMA__.observation
                    (slice_id, service, instance_ref, boundary, operation, outcome, status,
                     duration_ms, failure_category, correlation_ref, customer_ref, observed_at)
                SELECT v_slice_id, p_service, p_instance, x.boundary, x.operation, x.outcome,
                       x.status, x.duration_ms, x.failure_category, x.correlation_ref, x.customer_ref,
                       x.observed_at
                  FROM jsonb_to_recordset(p_observations) AS x(
                      boundary text, operation text, outcome text, status integer,
                      duration_ms integer, failure_category text, correlation_ref text,
                      customer_ref uuid, observed_at timestamptz)
                 WHERE NOT v_regression;

                UPDATE __SCHEMA__.producer_clock
                   SET last_observed_at = CASE
                           WHEN v_regression THEN last_observed_at
                           ELSE greatest(coalesce(last_observed_at, p_slice_end), p_slice_end)
                       END,
                       interrupted = coalesce(v_interrupted, false) OR v_regression,
                       updated_at = clock_timestamp()
                 WHERE service = p_service AND instance_ref = p_instance AND epoch = p_epoch;

                UPDATE __SCHEMA__.source_state
                   SET last_observed_at = CASE
                           WHEN v_regression THEN last_observed_at
                           ELSE greatest(coalesce(last_observed_at, p_slice_end), p_slice_end)
                       END,
                       active_sequence = p_sequence,
                       updated_at = clock_timestamp()
                 WHERE service = p_service AND instance_ref = p_instance;

                RETURN jsonb_build_object('status', 'accepted', 'slice', v_slice_id,
                                          'interrupted', v_regression);
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_reserve_launch(
                p_deployment text,
                p_service text,
                p_instance text,
                p_epoch uuid,
                p_proof_hash text,
                p_lifetime_seconds integer,
                p_guard text,
                p_host_utc timestamptz,
                p_monotonic_ms bigint)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_active_generation bigint;
                v_active_epoch uuid;
                v_last_issued bigint;
                v_generation bigint;
                v_expires_at timestamptz;
                v_issued_at timestamptz;
                v_clock jsonb;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'deployment_mismatch');
                END IF;
                IF p_service IS NULL OR p_service NOT IN ('frontend','backend') OR p_instance IS NULL
                   OR p_instance !~ '^[A-Za-z0-9._-]{1,128}$' THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_source');
                END IF;
                IF p_lifetime_seconds IS NULL OR p_lifetime_seconds < 1 OR p_lifetime_seconds > 600 THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_lifetime');
                END IF;

                PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));

                v_clock := __SCHEMA__.oh_clock_check(p_deployment, p_guard, p_host_utc, p_monotonic_ms, null);
                IF NOT coalesce((v_clock -> 'allowed')::boolean, false) THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', v_clock ->> 'reason');
                END IF;
                v_issued_at := (v_clock ->> 'db_utc')::timestamptz;
                v_expires_at := v_issued_at + make_interval(secs => p_lifetime_seconds);

                INSERT INTO __SCHEMA__.source_state (service, instance_ref)
                VALUES (p_service, p_instance)
                ON CONFLICT (service, instance_ref) DO NOTHING;
                SELECT active_generation, active_epoch, last_issued_generation
                  INTO v_active_generation, v_active_epoch, v_last_issued
                  FROM __SCHEMA__.source_state
                 WHERE service = p_service AND instance_ref = p_instance
                 FOR UPDATE;

                SELECT greatest(coalesce(v_active_generation, 0),
                                coalesce(v_last_issued, 0),
                                coalesce(max(generation), 0)) + 1
                  INTO v_generation
                  FROM __SCHEMA__.launch_reservation
                 WHERE service = p_service AND instance_ref = p_instance;
                -- A checkpoint can contain a legacy receipt issued before
                -- reservation was guarded. Never invert that interval.
                UPDATE __SCHEMA__.handoff SET ends_at = least(ends_at, v_issued_at)
                 WHERE service = p_service AND instance_ref = p_instance AND generation = v_last_issued
                   AND starts_at <= v_issued_at;
                DELETE FROM __SCHEMA__.launch_reservation
                 WHERE service = p_service AND instance_ref = p_instance
                   AND (consumed_at IS NULL OR generation IS DISTINCT FROM v_active_generation);

                IF v_active_generation IS NOT NULL THEN
                    INSERT INTO __SCHEMA__.handoff (service, instance_ref, generation, starts_at, ends_at)
                    VALUES (p_service, p_instance, v_generation, v_issued_at, v_expires_at);
                END IF;

                INSERT INTO __SCHEMA__.launch_reservation
                    (service, instance_ref, generation, epoch, proof_hash,
                     predecessor_generation, predecessor_epoch, issued_at, expires_at)
                VALUES
                    (p_service, p_instance, v_generation, p_epoch, p_proof_hash,
                     v_active_generation, v_active_epoch, v_issued_at, v_expires_at);

                UPDATE __SCHEMA__.source_state
                   SET last_issued_generation = v_generation,
                       updated_at = v_issued_at
                 WHERE service = p_service AND instance_ref = p_instance;

                RETURN jsonb_build_object(
                    'status', 'reserved',
                    'generation', v_generation,
                    'predecessor_generation', v_active_generation,
                    'predecessor_epoch', v_active_epoch,
                    'expires_at', v_expires_at);
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_reap(
                p_deployment text,
                p_guard text,
                p_host_utc timestamptz,
                p_monotonic_ms bigint,
                p_limit integer)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_clock jsonb;
                v_cutoff timestamptz;
                v_observations integer;
                v_slices integer;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', 'deployment_mismatch');
                END IF;
                IF p_limit IS NULL OR p_limit < 1 OR p_limit > 1000 THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_limit');
                END IF;

                v_clock := __SCHEMA__.oh_clock_check(p_deployment, p_guard, p_host_utc, p_monotonic_ms, null);
                IF NOT coalesce((v_clock -> 'allowed')::boolean, false) THEN
                    RETURN jsonb_build_object('status', 'unavailable',
                                              'reason', coalesce(v_clock ->> 'reason', 'clock'));
                END IF;
                v_cutoff := (v_clock ->> 'cutoff')::timestamptz;

                -- Block concurrent ADD FOREIGN KEY until the sweep commits.
                -- The only inbound reference in the installed schema is
                -- observation.slice_id -> coverage_slice.slice_id.
                LOCK TABLE __SCHEMA__.handoff, __SCHEMA__.observation, __SCHEMA__.coverage_slice,
                           __SCHEMA__.inventory, __SCHEMA__.producer_clock IN ROW EXCLUSIVE MODE;
                IF EXISTS (SELECT FROM pg_constraint WHERE contype = 'f' AND confrelid IN
                           ('__SCHEMA__.handoff'::regclass, '__SCHEMA__.observation'::regclass,
                            '__SCHEMA__.coverage_slice'::regclass, '__SCHEMA__.inventory'::regclass,
                            '__SCHEMA__.producer_clock'::regclass)
                           AND NOT (conrelid = '__SCHEMA__.observation'::regclass
                                    AND confrelid = '__SCHEMA__.coverage_slice'::regclass
                                    AND conname = 'observation_slice_id_fkey')) THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', 'unsafe_dependency');
                END IF;

                WITH stale_launch AS (
                    SELECT service, instance_ref, generation
                      FROM __SCHEMA__.launch_reservation
                     WHERE expires_at <= (v_clock ->> 'db_utc')::timestamptz
                        OR superseded_at IS NOT NULL
                     ORDER BY generation
                     LIMIT p_limit
                     FOR UPDATE SKIP LOCKED
                )
                DELETE FROM __SCHEMA__.launch_reservation AS l
                 WHERE (l.service, l.instance_ref, l.generation) IN
                       (SELECT service, instance_ref, generation FROM stale_launch);

                DELETE FROM __SCHEMA__.handoff
                 WHERE (service, instance_ref, generation) IN (
                    SELECT service, instance_ref, generation FROM __SCHEMA__.handoff
                     WHERE ends_at <= v_cutoff ORDER BY ends_at LIMIT p_limit FOR UPDATE SKIP LOCKED);

                WITH expired AS (
                    SELECT observation_id FROM __SCHEMA__.observation
                     WHERE observed_at < v_cutoff
                     ORDER BY observed_at
                     LIMIT p_limit
                )
                DELETE FROM __SCHEMA__.observation
                 WHERE observation_id IN (SELECT observation_id FROM expired);
                GET DIAGNOSTICS v_observations = ROW_COUNT;

                WITH expired AS (
                    SELECT slice_id FROM __SCHEMA__.coverage_slice AS s
                     WHERE s.slice_end < v_cutoff
                       AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.observation AS o WHERE o.slice_id = s.slice_id)
                     ORDER BY s.slice_end
                     LIMIT p_limit
                )
                DELETE FROM __SCHEMA__.coverage_slice
                 WHERE slice_id IN (SELECT slice_id FROM expired);
                GET DIAGNOSTICS v_slices = ROW_COUNT;

                WITH stale_guards AS (
                    SELECT guard_id FROM __SCHEMA__.clock_guard
                     WHERE updated_at < v_cutoff ORDER BY updated_at LIMIT p_limit
                )
                DELETE FROM __SCHEMA__.clock_guard
                 WHERE guard_id IN (SELECT guard_id FROM stale_guards);

                WITH stale_resume AS (
                    SELECT guard_id FROM __SCHEMA__.clock_resume
                     WHERE created_at < v_cutoff ORDER BY created_at LIMIT p_limit
                )
                DELETE FROM __SCHEMA__.clock_resume
                 WHERE guard_id IN (SELECT guard_id FROM stale_resume);

                WITH stale_inventory AS (
                    SELECT generation FROM __SCHEMA__.inventory
                     WHERE effective_to IS NOT NULL AND effective_to < v_cutoff
                       AND generation < (SELECT max(generation) FROM __SCHEMA__.inventory)
                     ORDER BY generation
                     LIMIT p_limit
                )
                DELETE FROM __SCHEMA__.inventory
                 WHERE generation IN (SELECT generation FROM stale_inventory);

                WITH stale_producers AS (
                    SELECT service, instance_ref, epoch FROM __SCHEMA__.producer_clock
                     WHERE updated_at < v_cutoff
                     ORDER BY updated_at
                     LIMIT p_limit
                )
                DELETE FROM __SCHEMA__.producer_clock AS p
                 WHERE (p.service, p.instance_ref, p.epoch) IN
                       (SELECT service, instance_ref, epoch FROM stale_producers);

                RETURN jsonb_build_object('status', 'ok',
                                          'observations', v_observations,
                                          'slices', v_slices,
                                          'cutoff', v_cutoff);
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_apply_inventory(
                p_deployment text,
                p_generation bigint,
                p_effective_from timestamptz,
                p_effective_to timestamptz,
                p_expected jsonb)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_max bigint;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'deployment_mismatch');
                END IF;
                IF p_generation IS NULL OR p_generation < 1
                   OR p_effective_from IS NULL
                   OR p_effective_to IS NULL
                   OR p_effective_to <= p_effective_from
                   OR p_effective_to > p_effective_from + interval '30 days'
                   OR jsonb_typeof(p_expected) <> 'object' THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid');
                END IF;
                IF EXISTS (
                    SELECT 1 FROM jsonb_each(p_expected) AS e
                     WHERE e.key NOT IN ('frontend', 'backend')
                        OR jsonb_typeof(e.value) <> 'array') THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_roster');
                END IF;
                IF EXISTS (
                    SELECT 1 FROM jsonb_each(p_expected) AS e,
                                  jsonb_array_elements(e.value) AS v
                     WHERE jsonb_typeof(v) <> 'string'
                        OR (v #>> '{}') !~ '^[A-Za-z0-9._-]{1,128}$') THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_instance');
                END IF;

                PERFORM pg_advisory_xact_lock(hashtextextended('operational_health_inventory', 0));
                SELECT coalesce(max(generation), 0) INTO v_max FROM __SCHEMA__.inventory;
                IF p_generation <= v_max THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_generation');
                END IF;

                INSERT INTO __SCHEMA__.inventory (generation, effective_from, effective_to, expected)
                VALUES (p_generation, p_effective_from, p_effective_to, p_expected);

                RETURN jsonb_build_object('status', 'applied', 'generation', p_generation);
            END;
            $function$;

            CREATE OR REPLACE FUNCTION __SCHEMA__.oh_resume_clock(
                p_deployment text,
                p_guard text,
                p_host_utc timestamptz,
                p_monotonic_ms bigint)
            RETURNS jsonb
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, __SCHEMA__, pg_temp
            AS $function$
            DECLARE
                v_state __SCHEMA__.clock_state%ROWTYPE;
                v_resume __SCHEMA__.clock_resume%ROWTYPE;
                v_sample __SCHEMA__.clock_sample%ROWTYPE;
                v_db timestamptz;
                v_fence timestamptz;
            BEGIN
                IF NOT EXISTS (SELECT FROM __SCHEMA__.runtime_status WHERE deployment_ref = p_deployment AND schema_version = 1) THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'deployment_mismatch');
                END IF;
                IF p_guard IS NULL OR length(p_guard) = 0 OR p_host_utc IS NULL OR p_monotonic_ms IS NULL THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid');
                END IF;

                v_sample := __SCHEMA__.oh_take_sample(p_host_utc, p_monotonic_ms);
                SELECT * INTO v_state FROM __SCHEMA__.clock_state WHERE singleton = true FOR UPDATE;
                IF NOT FOUND THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'not_initialized');
                END IF;
                IF NOT v_state.incident THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'no_incident');
                END IF;

                v_db := v_sample.db_utc;
                IF v_db IS NULL OR v_db < v_sample.host_before - interval '2 seconds' OR v_db > p_host_utc + interval '2 seconds' THEN
                    DELETE FROM __SCHEMA__.clock_resume WHERE guard_id = p_guard;
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'clock_disagreement');
                END IF;
                IF v_state.fence IS NOT NULL AND v_db < v_state.fence THEN
                    DELETE FROM __SCHEMA__.clock_resume WHERE guard_id = p_guard;
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'behind_fence');
                END IF;

                SELECT * INTO v_resume FROM __SCHEMA__.clock_resume
                 WHERE guard_id = p_guard FOR UPDATE;
                IF NOT FOUND THEN
                    INSERT INTO __SCHEMA__.clock_resume
                        (guard_id, first_host_utc, first_monotonic_ms, first_db_utc)
                    VALUES (p_guard, p_host_utc, p_monotonic_ms, v_db);
                    RETURN jsonb_build_object('status', 'confirm');
                END IF;

                IF v_sample.monotonic_before - v_resume.first_monotonic_ms < 1000 THEN
                    RETURN jsonb_build_object('status', 'confirm');
                END IF;
                IF p_monotonic_ms - v_resume.first_monotonic_ms > 5000
                   OR p_host_utc < v_resume.first_host_utc OR v_db < v_resume.first_db_utc
                   OR abs(extract(epoch FROM (p_host_utc - v_resume.first_host_utc)) * 1000
                          - (p_monotonic_ms - v_resume.first_monotonic_ms)) > 2000
                   OR abs(extract(epoch FROM
                       ((v_db - v_resume.first_db_utc)
                        - ((p_monotonic_ms - v_resume.first_monotonic_ms) * interval '1 millisecond')))) > 2 THEN
                    DELETE FROM __SCHEMA__.clock_resume WHERE guard_id = p_guard;
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'unstable_samples');
                END IF;

                v_fence := greatest(coalesce(v_state.fence, v_db), v_db);
                UPDATE __SCHEMA__.clock_state
                   SET incident = false,
                       incident_at = null,
                       incident_reason = null,
                       fence = v_fence,
                       last_validated_at = v_db,
                       last_monotonic_ms = p_monotonic_ms,
                       last_guard_id = p_guard,
                       coverage_floor = v_db,
                       updated_at = clock_timestamp()
                 WHERE singleton = true;
                -- Only the maintainer just demonstrated two stable pairs.
                -- Surviving processes must qualify against corrected UTC,
                -- not compare it with a pre-incident monotonic reference.
                DELETE FROM __SCHEMA__.clock_guard WHERE guard_id <> p_guard;
                UPDATE __SCHEMA__.clock_guard
                   SET qualified = true,
                       last_host_utc = p_host_utc,
                       last_monotonic_ms = p_monotonic_ms,
                       last_validated_at = v_db,
                       updated_at = clock_timestamp()
                 WHERE guard_id = p_guard;
                DELETE FROM __SCHEMA__.clock_resume;

                RETURN jsonb_build_object('status', 'resumed', 'fence', v_fence, 'floor', v_db);
            END;
            $function$;

            REVOKE ALL ON SCHEMA __SCHEMA__ FROM PUBLIC;
            REVOKE ALL ON ALL TABLES IN SCHEMA __SCHEMA__ FROM PUBLIC;
            REVOKE ALL ON ALL FUNCTIONS IN SCHEMA __SCHEMA__ FROM PUBLIC;

            GRANT USAGE ON SCHEMA __SCHEMA__ TO __RUNTIME__;
            REVOKE ALL ON __SCHEMA__.source_state, __SCHEMA__.coverage_slice,
                          __SCHEMA__.producer_clock
                FROM __RUNTIME__;
            GRANT SELECT ON __SCHEMA__.observation, __SCHEMA__.inventory, __SCHEMA__.handoff,
                            __SCHEMA__.clock_state, __SCHEMA__.source_status,
                            __SCHEMA__.coverage_status, __SCHEMA__.producer_status,
                            __SCHEMA__.pending_status, __SCHEMA__.runtime_status
                TO __RUNTIME__;
            GRANT EXECUTE ON FUNCTION __SCHEMA__.oh_sample_clock(text, text, text, timestamptz, bigint)
                TO __RUNTIME__;
            GRANT EXECUTE ON FUNCTION __SCHEMA__.oh_clock_check(text, text, timestamptz, bigint, timestamptz)
                TO __RUNTIME__;
            GRANT EXECUTE ON FUNCTION __SCHEMA__.oh_activate(text, text, text, bigint, uuid, text, text, timestamptz, bigint)
                TO __RUNTIME__;
            GRANT EXECUTE ON FUNCTION __SCHEMA__.oh_append_batch(text, text, text, uuid, text, bigint, timestamptz, timestamptz, integer, text, text, jsonb, text, timestamptz, bigint)
                TO __RUNTIME__;
            GRANT EXECUTE ON FUNCTION __SCHEMA__.oh_reap(text, text, timestamptz, bigint, integer)
                TO __RUNTIME__;
            """.Replace("__SCHEMA__", identifier).Replace("__RUNTIME__", runtime);
    }
}
