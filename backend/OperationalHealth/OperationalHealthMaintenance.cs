using System.Globalization;
using System.Text.Json;
using argus.Server.Configuration;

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

    public static async Task<int> RunAsync(string[] args,
                                           MaintenanceSettings settings,
                                           CancellationToken cancellationToken = default)
    {
        int index = Array.FindIndex(args, argument => string.Equals(argument, "operational-health", StringComparison.Ordinal));
        if (index < 0 || index + 1 >= args.Length)
        {
            Console.Error.WriteLine("usage: operational-health <install|apply-inventory|reserve-launch|reap|resume-clock>");
            return 1;
        }

        string command = args[index + 1];
        string schema = OperationalHealthNames.ValidateIdentifier(
            settings.OperationalHealthSchema ?? OperationalHealthNames.Schema,
            "telemetry schema");

        try
        {
            var store = new OperationalHealthStore(settings.DatabaseUrl, schema);
            switch (command)
            {
                case "install":
                {
                    string deployment = settings.OperationalHealthDeployment
                        ?? throw new InvalidOperationException("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT is required for install");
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
                            "usage: operational-health apply-inventory <generation> <from-utc> <to-utc|-> <expected-json|->");
                    }

                    long generation = long.Parse(tail[0], CultureInfo.InvariantCulture);
                    DateTimeOffset from = DateTimeOffset.Parse(tail[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                    DateTimeOffset? to = tail[2] == "-"
                        ? null
                        : DateTimeOffset.Parse(tail[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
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
                    var clock = new OperationalHealthProcessClock();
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
                    var clock = new OperationalHealthProcessClock();
                    ClockResumeOutcome outcome = await store.ResumeClockAsync(
                        clock.GuardId,
                        clock.UtcNow,
                        clock.MonotonicMs,
                        cancellationToken);
                    WriteOutcome(outcome.Status, outcome.Reason);
                    return outcome.Status == "resumed" ? 0 : 1;
                }
                default:
                    Console.Error.WriteLine($"unknown operational-health command '{command}'");
                    return 1;
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"operational-health {command}: {exception.Message}");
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
