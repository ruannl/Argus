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
                observed_at timestamptz NOT NULL
            );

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
            SELECT service, instance_ref, generation, predecessor_generation, expires_at
              FROM __SCHEMA__.launch_reservation
             WHERE consumed_at IS NULL AND superseded_at IS NULL
               AND expires_at > clock_timestamp();

            CREATE OR REPLACE VIEW __SCHEMA__.runtime_status AS
            SELECT d.deployment_ref,
                   (SELECT max(version) FROM __SCHEMA__.schema_version) AS schema_version
              FROM __SCHEMA__.deployment AS d
             WHERE d.singleton;

            DROP FUNCTION IF EXISTS __SCHEMA__.oh_clock_check(text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_clock_check(text, text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_activate(text, text, bigint, uuid, text, text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_append_batch(text, text, uuid, text, bigint, timestamptz, timestamptz, integer, text, text, jsonb, text, timestamptz, bigint);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_reap(text, timestamptz, bigint, integer);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_apply_inventory(bigint, timestamptz, timestamptz, jsonb);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_reserve_launch(text, text, uuid, text, integer);
            DROP FUNCTION IF EXISTS __SCHEMA__.oh_resume_clock(text, timestamptz, bigint);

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
                v_fence timestamptz;
                v_reason text;
            BEGIN
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'deployment_mismatch');
                END IF;
                IF p_guard IS NULL OR length(p_guard) = 0 OR p_host_utc IS NULL OR p_monotonic_ms IS NULL THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'invalid', 'db_utc', clock_timestamp());
                END IF;

                INSERT INTO __SCHEMA__.clock_state (singleton) VALUES (true)
                ON CONFLICT (singleton) DO NOTHING;
                SELECT * INTO v_state FROM __SCHEMA__.clock_state WHERE singleton = true FOR UPDATE;
                v_db := clock_timestamp();

                IF p_deadline IS NOT NULL AND p_deadline <= v_db THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'expired', 'db_utc', v_db);
                END IF;

                IF v_state.incident THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'incident',
                                              'fence', v_state.fence, 'db_utc', v_db);
                END IF;

                IF v_state.fence IS NOT NULL AND v_db < v_state.fence THEN
                    v_reason := 'backward';
                ELSIF abs(extract(epoch FROM (v_db - p_host_utc))) > 2 THEN
                    v_reason := 'disagreement';
                END IF;

                SELECT * INTO v_guard FROM __SCHEMA__.clock_guard
                 WHERE guard_id = p_guard FOR UPDATE;

                IF v_reason IS NULL AND FOUND AND v_guard.qualified
                   AND v_guard.last_validated_at IS NOT NULL
                   AND v_guard.last_monotonic_ms IS NOT NULL
                   AND p_monotonic_ms >= v_guard.last_monotonic_ms
                   AND v_db > v_guard.last_validated_at
                       + ((p_monotonic_ms - v_guard.last_monotonic_ms) * interval '1 millisecond')
                       + interval '2 seconds' THEN
                    v_reason := 'forward';
                END IF;

                IF v_reason = 'disagreement' THEN
                    RETURN jsonb_build_object('allowed', false, 'reason', 'disagreement', 'db_utc', v_db);
                END IF;

                IF v_reason IS NOT NULL THEN
                    UPDATE __SCHEMA__.clock_state
                       SET incident = true,
                           incident_at = clock_timestamp(),
                           incident_reason = v_reason,
                           updated_at = clock_timestamp()
                     WHERE singleton = true;
                    RETURN jsonb_build_object('allowed', false, 'reason', v_reason,
                                              'fence', v_state.fence, 'db_utc', v_db);
                END IF;

                IF NOT FOUND THEN
                    INSERT INTO __SCHEMA__.clock_guard
                        (guard_id, first_host_utc, first_monotonic_ms,
                         last_host_utc, last_monotonic_ms, qualified)
                    VALUES (p_guard, p_host_utc, p_monotonic_ms, p_host_utc, p_monotonic_ms, false);
                    RETURN jsonb_build_object('allowed', false, 'reason', 'qualifying',
                                              'fence', v_state.fence, 'db_utc', v_db);
                END IF;

                IF NOT v_guard.qualified THEN
                    IF p_monotonic_ms - v_guard.first_monotonic_ms >= 1000
                       AND abs(extract(epoch FROM (p_host_utc - v_guard.first_host_utc))) <= 2 THEN
                        UPDATE __SCHEMA__.clock_guard
                           SET qualified = true,
                               last_host_utc = p_host_utc,
                               last_monotonic_ms = p_monotonic_ms,
                               last_validated_at = v_db,
                               updated_at = clock_timestamp()
                         WHERE guard_id = p_guard;
                    ELSIF p_monotonic_ms - v_guard.first_monotonic_ms > 2000 THEN
                        UPDATE __SCHEMA__.clock_guard
                           SET first_host_utc = p_host_utc,
                               first_monotonic_ms = p_monotonic_ms,
                               last_host_utc = p_host_utc,
                               last_monotonic_ms = p_monotonic_ms,
                               last_validated_at = null,
                               updated_at = clock_timestamp()
                         WHERE guard_id = p_guard;
                        RETURN jsonb_build_object('allowed', false, 'reason', 'qualifying',
                                                  'fence', v_state.fence, 'db_utc', v_db);
                    ELSE
                        UPDATE __SCHEMA__.clock_guard
                           SET last_host_utc = p_host_utc,
                               last_monotonic_ms = p_monotonic_ms,
                               updated_at = clock_timestamp()
                         WHERE guard_id = p_guard;
                        RETURN jsonb_build_object('allowed', false, 'reason', 'qualifying',
                                                  'fence', v_state.fence, 'db_utc', v_db);
                    END IF;
                ELSE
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
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', 'deployment_mismatch');
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));

                SELECT * INTO v_reservation FROM __SCHEMA__.launch_reservation
                 WHERE service = p_service AND instance_ref = p_instance AND generation = p_generation
                 FOR UPDATE;
                IF NOT FOUND THEN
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

                INSERT INTO __SCHEMA__.source_state (service, instance_ref)
                VALUES (p_service, p_instance)
                ON CONFLICT (service, instance_ref) DO NOTHING;
                SELECT * INTO v_state FROM __SCHEMA__.source_state
                 WHERE service = p_service AND instance_ref = p_instance FOR UPDATE;

                IF v_reservation.consumed_at IS NOT NULL THEN
                    IF v_state.active_generation = p_generation
                       AND v_state.active_epoch = p_epoch
                       AND v_state.active_proof_hash = p_proof_hash
                       AND v_reservation.expires_at > clock_timestamp() THEN
                        RETURN jsonb_build_object('status', 'active',
                                                  'generation', p_generation, 'epoch', p_epoch);
                    END IF;
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'not_pending');
                END IF;

                IF EXISTS (
                    SELECT 1 FROM __SCHEMA__.launch_reservation
                     WHERE service = p_service AND instance_ref = p_instance
                       AND generation > p_generation
                       AND consumed_at IS NULL AND superseded_at IS NULL) THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'superseded_reservation');
                END IF;

                IF v_state.last_issued_generation IS DISTINCT FROM p_generation THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_generation');
                END IF;

                IF v_reservation.predecessor_generation IS DISTINCT FROM v_state.active_generation
                   OR v_reservation.predecessor_epoch IS DISTINCT FROM v_state.active_epoch THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'stale_predecessor');
                END IF;

                IF v_reservation.expires_at <= clock_timestamp() THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'expired');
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
                IF v_reservation.expires_at <= v_db THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'expired');
                END IF;

                UPDATE __SCHEMA__.launch_reservation
                   SET consumed_at = clock_timestamp()
                 WHERE service = p_service AND instance_ref = p_instance AND generation = p_generation;
                UPDATE __SCHEMA__.source_state
                   SET active_generation = p_generation,
                       active_epoch = p_epoch,
                       active_proof_hash = p_proof_hash,
                       active_since = clock_timestamp(),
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
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
                    RETURN jsonb_build_object('status', 'unavailable', 'reason', 'deployment_mismatch');
                END IF;
                PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));

                SELECT * INTO v_state FROM __SCHEMA__.source_state
                 WHERE service = p_service AND instance_ref = p_instance FOR UPDATE;
                IF NOT FOUND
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
                          observed_at timestamptz)
                     WHERE x.boundary NOT IN ('frontend_operation', 'frontend_call', 'backend_rest')
                        OR x.outcome NOT IN ('success', 'expected_refusal', 'system_failure',
                                             'cancelled', 'unknown_completion')
                        OR x.operation IS NULL OR length(x.operation) = 0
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

                v_disposition := p_disposition;
                IF v_last_observed IS NOT NULL AND p_slice_start < v_last_observed THEN
                    v_regression := true;
                    v_disposition := 'partial';
                    v_interrupted := true;
                END IF;

                INSERT INTO __SCHEMA__.coverage_slice
                    (service, instance_ref, epoch, sequence, slice_start, slice_end,
                     event_count, disposition, payload_hash)
                VALUES
                    (p_service, p_instance, p_epoch, p_sequence, p_slice_start, p_slice_end,
                     p_count, v_disposition, p_payload_hash)
                RETURNING slice_id INTO v_slice_id;

                INSERT INTO __SCHEMA__.observation
                    (slice_id, service, instance_ref, boundary, operation, outcome, status,
                     duration_ms, failure_category, correlation_ref, observed_at)
                SELECT v_slice_id, p_service, p_instance, x.boundary, x.operation, x.outcome,
                       x.status, x.duration_ms, x.failure_category, x.correlation_ref, x.observed_at
                  FROM jsonb_to_recordset(p_observations) AS x(
                      boundary text, operation text, outcome text, status integer,
                      duration_ms integer, failure_category text, correlation_ref text,
                      observed_at timestamptz);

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
                p_lifetime_seconds integer)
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
            BEGIN
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'deployment_mismatch');
                END IF;
                IF p_lifetime_seconds IS NULL OR p_lifetime_seconds < 1 OR p_lifetime_seconds > 600 THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid_lifetime');
                END IF;

                PERFORM pg_advisory_xact_lock(hashtextextended(p_service || ':' || p_instance, 0));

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
                v_expires_at := clock_timestamp() + make_interval(secs => p_lifetime_seconds);

                UPDATE __SCHEMA__.launch_reservation
                   SET superseded_at = clock_timestamp()
                 WHERE service = p_service AND instance_ref = p_instance
                   AND consumed_at IS NULL AND superseded_at IS NULL;

                INSERT INTO __SCHEMA__.launch_reservation
                    (service, instance_ref, generation, epoch, proof_hash,
                     predecessor_generation, predecessor_epoch, expires_at)
                VALUES
                    (p_service, p_instance, v_generation, p_epoch, p_proof_hash,
                     v_active_generation, v_active_epoch, v_expires_at);

                UPDATE __SCHEMA__.source_state
                   SET last_issued_generation = v_generation,
                       updated_at = clock_timestamp()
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
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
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

                WITH stale_launch AS (
                    SELECT service, instance_ref, generation
                      FROM __SCHEMA__.launch_reservation
                     WHERE expires_at < v_cutoff
                        OR (consumed_at IS NOT NULL AND consumed_at < v_cutoff)
                        OR (superseded_at IS NOT NULL AND superseded_at < v_cutoff)
                     ORDER BY generation
                     LIMIT p_limit
                     FOR UPDATE SKIP LOCKED
                )
                DELETE FROM __SCHEMA__.launch_reservation AS l
                 WHERE (l.service, l.instance_ref, l.generation) IN
                       (SELECT service, instance_ref, generation FROM stale_launch);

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
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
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
                v_db timestamptz;
                v_fence timestamptz;
            BEGIN
                IF p_deployment IS NULL
                   OR NOT EXISTS (SELECT 1 FROM __SCHEMA__.deployment WHERE deployment_ref = p_deployment)
                   OR (SELECT coalesce(max(version), 0) FROM __SCHEMA__.schema_version) <> 1 THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'deployment_mismatch');
                END IF;
                IF p_guard IS NULL OR length(p_guard) = 0 OR p_host_utc IS NULL OR p_monotonic_ms IS NULL THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'invalid');
                END IF;

                SELECT * INTO v_state FROM __SCHEMA__.clock_state WHERE singleton = true FOR UPDATE;
                IF NOT FOUND THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'not_initialized');
                END IF;
                IF NOT v_state.incident THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'no_incident');
                END IF;

                v_db := clock_timestamp();
                IF abs(extract(epoch FROM (v_db - p_host_utc))) > 2 THEN
                    RETURN jsonb_build_object('status', 'rejected', 'reason', 'clock_disagreement');
                END IF;
                IF v_state.fence IS NOT NULL AND v_db < v_state.fence THEN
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

                IF p_monotonic_ms - v_resume.first_monotonic_ms < 1000 THEN
                    RETURN jsonb_build_object('status', 'confirm');
                END IF;
                IF abs(extract(epoch FROM (p_host_utc - v_resume.first_host_utc))) > 2
                   OR abs(extract(epoch FROM (v_db - v_resume.first_db_utc))) > 2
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
                UPDATE __SCHEMA__.clock_guard
                   SET qualified = true,
                       last_host_utc = p_host_utc,
                       last_monotonic_ms = p_monotonic_ms,
                       last_validated_at = v_db,
                       updated_at = clock_timestamp()
                 WHERE guard_id = p_guard;
                DELETE FROM __SCHEMA__.clock_resume WHERE guard_id = p_guard;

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
            GRANT SELECT ON __SCHEMA__.observation, __SCHEMA__.inventory,
                            __SCHEMA__.clock_state, __SCHEMA__.source_status,
                            __SCHEMA__.coverage_status, __SCHEMA__.producer_status,
                            __SCHEMA__.pending_status, __SCHEMA__.runtime_status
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
