using System.Globalization;
using System.Text.Json;
using argus.Server.Configuration;
using argus.Server.Data;

namespace argus.Server.OperationalHealth;

/// <summary>
/// Explicit telemetry maintenance. Every command runs in the existing
/// maintenance child as the non-superuser migrator acting as owner.
/// </summary>
public static class OperationalHealthMaintenance
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    internal static bool ValidArguments(string[] args) =>
        args.Length >= 2 && args[0] == "operational-health" &&
        args[1] switch
        {
            "install" or "resume-clock" => args.Length == 2,
            "apply-inventory" => args.Length == 6,
            "reserve-launch" => args.Length == 4,
            "reap" => args.Length == 2 || (args.Length == 3 && int.TryParse(args[2], out _)),
            _ => false,
        };

    public static async Task<int> RunAsync(string[] args,
                                           MaintenanceSettings settings,
                                           CancellationToken cancellationToken = default)
    {
        if (!ValidArguments(args))
        {
            Console.Error.WriteLine("usage: operational-health <install|apply-inventory|reserve-launch|reap|resume-clock>");
            return 1;
        }

        await RuntimeDatabaseValidator.ValidateExistingAsync(settings.DatabaseUrl, DatabaseIdentity.Maintenance, cancellationToken);
        const int index = 0;
        string command = args[1];
        string schema = OperationalHealthNames.Schema;
        if (!string.IsNullOrEmpty(settings.OperationalHealthSchema)
            && !string.Equals(settings.OperationalHealthSchema, schema, StringComparison.Ordinal))
        {
            Console.Error.WriteLine("operational-health: only the canonical telemetry schema is supported");
            return 1;
        }

        string deployment = settings.OperationalHealthDeployment
            ?? throw new InvalidOperationException("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT is required");

        try
        {
            OperationalHealthProcessClock clock = new();
            OperationalHealthStore store = new(settings.DatabaseUrl, schema, deployment) { Clock = clock };
            switch (command)
            {
                case "install":
                {
                    await OperationalHealthStore.InstallAsync(
                        settings.DatabaseUrl,
                        schema,
                        deployment,
                        cancellationToken);
                    Console.WriteLine($"operational-health: installed {schema}");
                    return 0;
                }
                case "apply-inventory":
                {
                    string[] tail = args[(index + 2)..];
                    if (tail.Length < 4)
                    {
                        throw new InvalidOperationException(
                            "usage: operational-health apply-inventory <generation> <from-utc> <to-utc> <expected-json|->");
                    }

                    long generation = long.Parse(tail[0], CultureInfo.InvariantCulture);
                    DateTimeOffset from = DateTimeOffset.Parse(tail[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    DateTimeOffset to = DateTimeOffset.Parse(tail[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    string expected = tail[3] == "-" ? await Console.In.ReadToEndAsync(cancellationToken) : tail[3];
                    InventoryOutcome outcome = await store.ApplyInventoryAsync(
                        generation,
                        from,
                        to,
                        expected,
                        cancellationToken);
                    WriteOutcome(outcome.Status, outcome.Reason);
                    return outcome.Status == "applied" ? 0 : 1;
                }
                case "reserve-launch":
                {
                    string[] tail = args[(index + 2)..];
                    if (tail.Length != 2)
                    {
                        throw new InvalidOperationException(
                            "usage: operational-health reserve-launch <service> <instance>");
                    }

                    LaunchGrant grant = await store.ReserveLaunchAsync(
                        tail[0],
                        tail[1],
                        OperationalHealthNames.LaunchGrantLifetime,
                        cancellationToken);
                    Console.WriteLine(JsonSerializer.Serialize(grant, _jsonOptions));
                    return 0;
                }
                case "reap":
                {
                    string[] tail = args[(index + 2)..];
                    int limit = tail.Length == 0
                        ? OperationalHealthNames.MaxReapBatch
                        : int.Parse(tail[0], CultureInfo.InvariantCulture);
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        ReapOutcome outcome = await store.ReapAsync(
                            clock.GuardId,
                            clock.UtcNow,
                            clock.MonotonicMs,
                            limit,
                            cancellationToken);
                        if (outcome.Status != "unavailable" || outcome.Reason != "qualifying")
                        {
                            WriteOutcome(outcome.Status, outcome.Reason);
                            return outcome.Status == "ok" ? 0 : 1;
                        }

                        await Task.Delay(1100, cancellationToken);
                    }

                    throw new InvalidOperationException("telemetry clock did not qualify");
                }
                case "resume-clock":
                {
                    ClockResumeOutcome outcome = await store.ResumeClockAsync(clock, cancellationToken);
                    WriteOutcome(outcome.Status, outcome.Reason);
                    return outcome.Status == "resumed" ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine("unknown operational-health command");
                    return 1;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.Error.WriteLine("operational-health: maintenance failed; check target, permissions, schema and inputs");
            return 1;
        }
    }

    private static void WriteOutcome(string status, string? reason)
    {
        Console.WriteLine(reason is null
            ? $"operational-health: {status}"
            : $"operational-health: {status} ({reason})");
    }
}
