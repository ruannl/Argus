namespace argus.Server.OperationalHealth;

/// <summary>
/// Fixed names and bounds for operational-health telemetry. Every structural
/// value derives from the product brand; none is a request or customer value.
/// </summary>
public static class OperationalHealthNames
{
    public const string Schema = Brand.ProductSlug + "_operational_health";

    public const string ServiceFrontend = "frontend";
    public const string ServiceBackend = "backend";

    public const string BoundaryFrontendOperation = "frontend_operation";
    public const string BoundaryFrontendCall = "frontend_call";
    public const string BoundaryBackendRest = "backend_rest";
    public const string BoundaryHttpProbe = "http_probe";
    public const string BoundaryDatabaseProbe = "database_probe";
    public const string BoundaryImportMilestone = "import_milestone";
    public const string BoundaryFrontendDiagnostic = "frontend_diagnostic";

    public const string PingPath = "/internal/operational-health/ping";
    public const string ProbeHeader = Brand.OperationalHealthProbeHeader;

    public const string OutcomeSuccess = "success";
    public const string OutcomeExpectedRefusal = "expected_refusal";
    public const string OutcomeSystemFailure = "system_failure";
    public const string OutcomeCancelled = "cancelled";
    public const string OutcomeUnknownCompletion = "unknown_completion";

    public const string DispositionComplete = "complete";
    public const string DispositionPartial = "partial";

    public const string CredentialHeader = Brand.OperationalHealthCredentialHeader;

    public const int MaxBatchBytes = 256 * 1024;
    public const int MaxObservationsPerSlice = 1000;
    public const int MaxReapBatch = 1000;

    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    public static readonly TimeSpan Staleness = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan LaunchGrantLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ClockDisagreementTolerance = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ClockQualification = TimeSpan.FromSeconds(1);
    // A producer host clock may lead PostgreSQL by just under the allowed
    // disagreement tolerance. Seal slightly behind wall time so a just-sealed
    // end stays admissible without rewriting observation timestamps or allowing
    // future slice admission.
    public static readonly TimeSpan ProducerSealMargin = TimeSpan.FromMilliseconds(2_250);

    private const string IdentifierPattern = @"\A[a-z][a-z0-9_]*\z";

    public static string ValidateIdentifier(string value, string name)
    {
        if (value.Length > 63 || !System.Text.RegularExpressions.Regex.IsMatch(value, IdentifierPattern))
        {
            throw new InvalidOperationException($"{name} must be a lowercase PostgreSQL identifier");
        }

        return value;
    }
}
