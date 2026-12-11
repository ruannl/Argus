using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using Npgsql;
using NpgsqlTypes;

namespace argus.Server.OperationalHealth;

public sealed record LaunchGrant(string Proof,
                                 long Generation,
                                 Guid Epoch,
                                 long? PredecessorGeneration,
                                 Guid? PredecessorEpoch,
                                 DateTimeOffset ExpiresAt);

public sealed record ActivationOutcome(string Status, string? Reason, long? Generation, Guid? Epoch);

public sealed record BatchOutcome(string Status, string? Reason, int Accepted, Guid? SliceId);

public sealed record ReapOutcome(string Status, string? Reason, int Observations, int Slices);

public sealed record ClockOutcome(bool Allowed,
                                  string Reason,
                                  DateTimeOffset? Fence,
                                  DateTimeOffset? Cutoff,
                                  DateTimeOffset? DatabaseUtc);

public sealed record InventoryOutcome(string Status, string? Reason);

public sealed record ClockResumeOutcome(string Status, string? Reason);

/// <summary>
/// Raw Npgsql access to the additive telemetry schema. Runtime callers use
/// the restricted login and only the proof-checked functions; maintenance
/// callers use the existing migrator login acting as owner.
/// </summary>
public sealed class OperationalHealthStore
{
    private readonly string _connectionString;
    private readonly string _schema;

    public OperationalHealthStore(string databaseUrl, string schema)
    {
        _connectionString = PersistenceOptions.BuildConnectionString(databaseUrl);
        _schema = OperationalHealthNames.ValidateIdentifier(schema, "telemetry schema");
    }

    public static async Task InstallAsync(string maintenanceDatabaseUrl,
                                          string schema,
                                          string deploymentReference,
                                          CancellationToken cancellationToken = default)
    {
        string identifier = OperationalHealthNames.ValidateIdentifier(schema, "telemetry schema");
        if (string.IsNullOrWhiteSpace(deploymentReference) || deploymentReference.Length > 128)
        {
            throw new InvalidOperationException("deployment reference is missing or invalid");
        }

        await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(maintenanceDatabaseUrl));
        await connection.OpenAsync(cancellationToken);

        await using (var ownerCommand = connection.CreateCommand())
        {
            ownerCommand.CommandText =
                "SELECT coalesce(pg_get_userbyid(n.nspowner), '') FROM pg_namespace n WHERE n.nspname = @schema";
            ownerCommand.Parameters.AddWithValue("schema", identifier);
            string? owner = (string?)await ownerCommand.ExecuteScalarAsync(cancellationToken);
            if (string.IsNullOrEmpty(owner))
            {
                throw new InvalidOperationException(
                    $"telemetry schema {identifier} does not exist; run the database-administrator provisioner first");
            }
            if (!string.Equals(owner, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"telemetry schema {identifier} is owned by {owner}, expected {DatabaseIsolationContract.OwnerRole}");
            }
        }

        await using (var installCommand = connection.CreateCommand())
        {
            installCommand.CommandText = OperationalHealthSchema.InstallScript(identifier);
            await installCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = $"SELECT coalesce(max(version), 0) FROM {identifier}.schema_version";
            long version = Convert.ToInt64(await versionCommand.ExecuteScalarAsync(cancellationToken) ?? 0L);
            if (version > 1)
            {
                throw new InvalidOperationException(
                    $"telemetry schema {identifier} has unsupported version {version}");
            }
            if (version == 0)
            {
                versionCommand.CommandText = $"INSERT INTO {identifier}.schema_version (version) VALUES (1)";
                await versionCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var bindingCommand = connection.CreateCommand())
        {
            bindingCommand.CommandText = $"""
                INSERT INTO {identifier}.deployment (singleton, deployment_ref)
                VALUES (true, @deployment)
                ON CONFLICT (singleton) DO NOTHING;
                """;
            bindingCommand.Parameters.AddWithValue("deployment", deploymentReference.Trim());
            await bindingCommand.ExecuteNonQueryAsync(cancellationToken);

            bindingCommand.CommandText = $"SELECT deployment_ref FROM {identifier}.deployment WHERE singleton = true";
            string? stored = (string?)await bindingCommand.ExecuteScalarAsync(cancellationToken);
            if (!string.Equals(stored, deploymentReference.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"telemetry schema {identifier} is bound to a different deployment reference");
            }
        }
    }

    public async Task<InventoryOutcome> ApplyInventoryAsync(long generation,
                                                            DateTimeOffset effectiveFrom,
                                                            DateTimeOffset? effectiveTo,
                                                            string expectedJson,
                                                            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_schema}.oh_apply_inventory(@generation, @from, @to, @expected)::text";
        command.Parameters.AddWithValue("generation", generation);
        command.Parameters.AddWithValue("from", effectiveFrom);
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz)
        {
            Value = effectiveTo is { } value ? value : DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter("expected", NpgsqlDbType.Jsonb) { Value = expectedJson });

        string json = (string)(await command.ExecuteScalarAsync(cancellationToken)
                               ?? throw new InvalidOperationException("inventory result was empty"));
        using JsonDocument document = JsonDocument.Parse(json);

        return new InventoryOutcome(RequiredString(document.RootElement, "status"),
                                    OptionalString(document.RootElement, "reason"));
    }

    public async Task<LaunchGrant> ReserveLaunchAsync(string service,
                                                      string instance,
                                                      TimeSpan lifetime,
                                                      CancellationToken cancellationToken = default)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@slot, 0))";
        command.Parameters.AddWithValue("slot", service + ":" + instance);
        await command.ExecuteNonQueryAsync(cancellationToken);

        command.CommandText = $"""
            INSERT INTO {_schema}.source_state (service, instance_ref)
            VALUES (@service, @instance)
            ON CONFLICT (service, instance_ref) DO NOTHING;

            SELECT coalesce(active_generation, 0), active_epoch
              FROM {_schema}.source_state
             WHERE service = @service AND instance_ref = @instance;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("service", service);
        command.Parameters.AddWithValue("instance", instance);

        long activeGeneration = 0;
        Guid? activeEpoch = null;
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                activeGeneration = reader.GetInt64(0);
                activeEpoch = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            }
        }

        command.CommandText = $"""
            SELECT coalesce(max(generation), 0)
              FROM {_schema}.launch_reservation
             WHERE service = @service AND instance_ref = @instance;
            """;
        long maxGeneration = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        long generation = Math.Max(activeGeneration, maxGeneration) + 1;
        Guid epoch = Guid.NewGuid();
        string proof = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        string proofHash = HashProof(proof);
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow.Add(lifetime);

        command.CommandText = $"""
            UPDATE {_schema}.launch_reservation
               SET superseded_at = clock_timestamp()
             WHERE service = @service AND instance_ref = @instance
               AND consumed_at IS NULL AND superseded_at IS NULL;

            INSERT INTO {_schema}.launch_reservation
                (service, instance_ref, generation, epoch, proof_hash,
                 predecessor_generation, predecessor_epoch, expires_at)
            VALUES
                (@service, @instance, @generation, @epoch, @proof_hash,
                 @predecessor_generation, @predecessor_epoch, @expires_at);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("service", service);
        command.Parameters.AddWithValue("instance", instance);
        command.Parameters.AddWithValue("generation", generation);
        command.Parameters.AddWithValue("epoch", epoch);
        command.Parameters.AddWithValue("proof_hash", proofHash);
        command.Parameters.Add(new NpgsqlParameter("predecessor_generation", NpgsqlDbType.Bigint)
        {
            Value = activeGeneration == 0 ? DBNull.Value : activeGeneration,
        });
        command.Parameters.Add(new NpgsqlParameter("predecessor_epoch", NpgsqlDbType.Uuid)
        {
            Value = activeEpoch is { } value ? value : DBNull.Value,
        });
        command.Parameters.AddWithValue("expires_at", expiresAt);
        await command.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new LaunchGrant(proof,
                               generation,
                               epoch,
                               activeGeneration == 0 ? null : activeGeneration,
                               activeEpoch,
                               expiresAt);
    }

    public async Task<ActivationOutcome> ActivateAsync(string service,
                                                       string instance,
                                                       long generation,
                                                       Guid epoch,
                                                       string proof,
                                                       string guardId,
                                                       DateTimeOffset hostUtc,
                                                       long monotonicMs,
                                                       CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {_schema}.oh_activate(@service, @instance, @generation, @epoch,
                                        @proof_hash, @guard, @host_utc, @monotonic)::text
            """;
        command.Parameters.AddWithValue("service", service);
        command.Parameters.AddWithValue("instance", instance);
        command.Parameters.AddWithValue("generation", generation);
        command.Parameters.AddWithValue("epoch", epoch);
        command.Parameters.AddWithValue("proof_hash", HashProof(proof));
        command.Parameters.AddWithValue("guard", guardId);
        command.Parameters.AddWithValue("host_utc", hostUtc);
        command.Parameters.AddWithValue("monotonic", monotonicMs);

        string json = (string)(await command.ExecuteScalarAsync(cancellationToken)
                               ?? throw new InvalidOperationException("activation result was empty"));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ActivationOutcome(RequiredString(root, "status"),
                                     OptionalString(root, "reason"),
                                     OptionalInt64(root, "generation"),
                                     OptionalGuid(root, "epoch"));
    }

    public async Task<BatchOutcome> AppendBatchAsync(string service,
                                                     string instance,
                                                     Guid epoch,
                                                     string proof,
                                                     long sequence,
                                                     DateTimeOffset sliceStart,
                                                     DateTimeOffset sliceEnd,
                                                     int count,
                                                     string disposition,
                                                     string payloadHash,
                                                     string observationsJson,
                                                     string guardId,
                                                     DateTimeOffset hostUtc,
                                                     long monotonicMs,
                                                     CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {_schema}.oh_append_batch(@service, @instance, @epoch, @proof_hash,
                                             @sequence, @start, @end, @count, @disposition,
                                             @payload_hash, @observations, @guard, @host_utc,
                                             @monotonic)::text
            """;
        command.Parameters.AddWithValue("service", service);
        command.Parameters.AddWithValue("instance", instance);
        command.Parameters.AddWithValue("epoch", epoch);
        command.Parameters.AddWithValue("proof_hash", HashProof(proof));
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("start", sliceStart);
        command.Parameters.AddWithValue("end", sliceEnd);
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("disposition", disposition);
        command.Parameters.AddWithValue("payload_hash", payloadHash);
        command.Parameters.Add(new NpgsqlParameter("observations", NpgsqlDbType.Jsonb)
        {
            Value = observationsJson,
        });
        command.Parameters.AddWithValue("guard", guardId);
        command.Parameters.AddWithValue("host_utc", hostUtc);
        command.Parameters.AddWithValue("monotonic", monotonicMs);

        string json = (string)(await command.ExecuteScalarAsync(cancellationToken)
                               ?? throw new InvalidOperationException("batch result was empty"));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Guid? sliceId = null;
        if (root.TryGetProperty("slice", out JsonElement slice) && slice.ValueKind == JsonValueKind.String)
        {
            sliceId = slice.GetGuid();
        }

        return new BatchOutcome(RequiredString(root, "status"),
                                OptionalString(root, "reason"),
                                OptionalInt32(root, "accepted") ?? 0,
                                sliceId);
    }

    public async Task<ReapOutcome> ReapAsync(string guardId,
                                             DateTimeOffset hostUtc,
                                             long monotonicMs,
                                             int limit,
                                             CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_schema}.oh_reap(@guard, @host_utc, @monotonic, @limit)::text";
        command.Parameters.AddWithValue("guard", guardId);
        command.Parameters.AddWithValue("host_utc", hostUtc);
        command.Parameters.AddWithValue("monotonic", monotonicMs);
        command.Parameters.AddWithValue("limit", limit);

        string json = (string)(await command.ExecuteScalarAsync(cancellationToken)
                               ?? throw new InvalidOperationException("reap result was empty"));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ReapOutcome(RequiredString(root, "status"),
                               OptionalString(root, "reason"),
                               OptionalInt32(root, "observations") ?? 0,
                               OptionalInt32(root, "slices") ?? 0);
    }

    public async Task<ClockOutcome> CheckClockAsync(string guardId,
                                                    DateTimeOffset hostUtc,
                                                    long monotonicMs,
                                                    CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_schema}.oh_clock_check(@guard, @host_utc, @monotonic)::text";
        command.Parameters.AddWithValue("guard", guardId);
        command.Parameters.AddWithValue("host_utc", hostUtc);
        command.Parameters.AddWithValue("monotonic", monotonicMs);

        string json = (string)(await command.ExecuteScalarAsync(cancellationToken)
                               ?? throw new InvalidOperationException("clock result was empty"));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ClockOutcome(root.GetProperty("allowed").GetBoolean(),
                                RequiredString(root, "reason"),
                                OptionalDateTimeOffset(root, "fence"),
                                OptionalDateTimeOffset(root, "cutoff"),
                                OptionalDateTimeOffset(root, "db_utc"));
    }

    /// <summary>
    /// Phase 1 read admission seam. The opaque saved anchor is validated by
    /// the later read projection; the guarded clock cannot be bypassed by a
    /// saved cursor, and an incident returns no data-bearing admission.
    /// </summary>
    public Task<ClockOutcome> AdmitReadAsync(string? savedAnchor,
                                             string guardId,
                                             DateTimeOffset hostUtc,
                                             long monotonicMs,
                                             CancellationToken cancellationToken = default)
    {
        _ = savedAnchor;

        return CheckClockAsync(guardId, hostUtc, monotonicMs, cancellationToken);
    }

    public async Task<ClockResumeOutcome> ResumeClockAsync(string guardId,
                                                           DateTimeOffset hostUtc,
                                                           long monotonicMs,
                                                           CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_schema}.oh_resume_clock(@guard, @host_utc, @monotonic)::text";
        command.Parameters.AddWithValue("guard", guardId);
        command.Parameters.AddWithValue("host_utc", hostUtc);
        command.Parameters.AddWithValue("monotonic", monotonicMs);

        string json = (string)(await command.ExecuteScalarAsync(cancellationToken)
                               ?? throw new InvalidOperationException("clock resume result was empty"));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ClockResumeOutcome(RequiredString(root, "status"),
                                      OptionalString(root, "reason"));
    }

    public async Task<string> ReadDeploymentAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT deployment_ref FROM {_schema}.deployment WHERE singleton = true";

        return (string)(await command.ExecuteScalarAsync(cancellationToken)
                        ?? throw new InvalidOperationException("telemetry deployment is not installed"));
    }

    public static string HashProof(string proof)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(proof));
        return Convert.ToHexStringLower(hash);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    private static string RequiredString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new InvalidOperationException($"telemetry result is missing {name}");

    private static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? OptionalInt64(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64()
            : null;

    private static int? OptionalInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    private static Guid? OptionalGuid(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetGuid()
            : null;

    private static DateTimeOffset? OptionalDateTimeOffset(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetDateTimeOffset()
            : null;
}
