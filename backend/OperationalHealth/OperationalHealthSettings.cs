using System.Text.Json;
using argus.Server.Configuration;

namespace argus.Server.OperationalHealth;

/// <summary>
/// Optional telemetry configuration. A missing or invalid value disables only
/// the affected telemetry path; customer startup and routes are unaffected.
/// </summary>
public sealed class OperationalHealthSettings
{
    private static readonly JsonSerializerOptions _registryOptions = new() { AllowDuplicateProperties = false };
    public required bool BackendEnabled { get; init; }
    public required bool CollectorEnabled { get; init; }
    public required string Deployment { get; init; }
    public required string Instance { get; init; }
    public string? LaunchProof { get; init; }
    public long LaunchGeneration { get; init; }
    public Guid LaunchEpoch { get; init; }
    public required IReadOnlyDictionary<string, string> FrontendCredentials { get; init; }
    public string? BackendDisabledReason { get; init; }
    public string? CollectorDisabledReason { get; init; }

    public bool AnyEnabled => BackendEnabled || CollectorEnabled;

    public static OperationalHealthSettings FromAppSettings(AppSettings settings)
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!settings.OperationalHealthEnabled)
        {
            return new OperationalHealthSettings
            {
                BackendEnabled = false,
                CollectorEnabled = false,
                Deployment = string.Empty,
                Instance = string.Empty,
                FrontendCredentials = empty,
                BackendDisabledReason = "telemetry is not enabled",
                CollectorDisabledReason = "telemetry is not enabled",
            };
        }

        string? deployment = NormalizeReference(settings.OperationalHealthDeployment);
        string? instance = NormalizeReference(settings.OperationalHealthInstance);
        if (deployment is null || instance is null)
        {
            return new OperationalHealthSettings
            {
                BackendEnabled = false,
                CollectorEnabled = false,
                Deployment = string.Empty,
                Instance = string.Empty,
                FrontendCredentials = empty,
                BackendDisabledReason = "deployment or instance reference is missing or invalid",
                CollectorDisabledReason = "deployment or instance reference is missing or invalid",
            };
        }

        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
        string? collectorReason = null;
        if (string.IsNullOrWhiteSpace(settings.OperationalHealthFrontendCredentials))
        {
            collectorReason = "frontend credential registry is empty";
        }
        else
        {
            try
            {
                Dictionary<string, string>? parsed =
                    JsonSerializer.Deserialize<Dictionary<string, string>>(settings.OperationalHealthFrontendCredentials, _registryOptions);
                if (parsed is null || parsed.Count == 0)
                {
                    collectorReason = "frontend credential registry is empty";
                }
                else
                {
                    var seenCredentials = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in parsed)
                    {
                        string? credentialInstance = NormalizeReference(item.Key);
                        if (credentialInstance is null
                            || credentials.ContainsKey(credentialInstance)
                            || string.IsNullOrWhiteSpace(item.Value)
                            || item.Value.Length < 32
                            || string.Equals(item.Value, settings.ApiSecret, StringComparison.Ordinal)
                            || !seenCredentials.Add(item.Value))
                        {
                            collectorReason = "frontend credential registry contains an invalid or reused entry";
                            credentials.Clear();
                            break;
                        }

                        credentials[credentialInstance] = item.Value;
                    }
                }
            }
            catch (JsonException)
            {
                collectorReason = "frontend credential registry is not valid JSON";
            }
        }

        bool backendReady =
            !string.IsNullOrEmpty(settings.OperationalHealthLaunchProof) &&
            settings.OperationalHealthLaunchGeneration is > 0 &&
            settings.OperationalHealthLaunchEpoch is { } launchEpoch && launchEpoch != Guid.Empty;
        string? backendReason = backendReady ? null : "backend launch grant is missing";

        return new OperationalHealthSettings
        {
            BackendEnabled = backendReady,
            CollectorEnabled = collectorReason is null,
            Deployment = deployment,
            Instance = instance,
            LaunchProof = settings.OperationalHealthLaunchProof,
            LaunchGeneration = settings.OperationalHealthLaunchGeneration ?? 0,
            LaunchEpoch = settings.OperationalHealthLaunchEpoch ?? Guid.Empty,
            FrontendCredentials = credentials,
            BackendDisabledReason = backendReason,
            CollectorDisabledReason = collectorReason,
        };
    }

    private static string? NormalizeReference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        if (trimmed.Length > 128 ||
            trimmed.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
        {
            return null;
        }

        return trimmed;
    }
}
