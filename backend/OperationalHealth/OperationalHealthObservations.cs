using System.Diagnostics;
using argus.Server.Configuration;
using argus.Server.Http;

namespace argus.Server.OperationalHealth;

internal sealed record OperationalObservation(string Boundary,
                                              string Operation,
                                              string Outcome,
                                              int? Status,
                                              int? DurationMs,
                                              string? FailureCategory,
                                              string? CorrelationRef,
                                              DateTimeOffset ObservedAt,
                                              Guid? CustomerRef = null);

internal sealed class OperationalHealthObservations(IOperationalHealthClock clock)
{
    internal BoundedTelemetryQueue<OperationalObservation> Queue { get; } = new(OperationalHealthNames.MaxObservationsPerSlice);
    // Use PostgreSQL timestamp precision for both event stamps and cutoffs.
    internal DateTimeOffset UtcNow
    {
        get
        {
            DateTimeOffset now = clock.UtcNow;
            return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        }
    }

    internal void Record(string boundary,
                         string operation,
                         string outcome,
                         int? status = null,
                         int? durationMs = null,
                         string? category = null,
                         string? correlation = null,
                         Guid? customerRef = null)
    {
        try
        {
            Guid? failureCustomer = outcome == OperationalHealthNames.OutcomeSystemFailure ? customerRef : null;
            Queue.TryEnqueue(() => new(boundary, operation, outcome, status, durationMs, category, correlation, UtcNow, failureCustomer));
        }
        catch (Exception)
        {
            // The side channel cannot change a customer result or surface input.
            Queue.MarkInterrupted();
        }
    }

    internal DateTimeOffset BeginCoverage() => Queue.BeginCoverage(() => UtcNow);

    internal (DateTimeOffset End, OperationalObservation[] Items, string Disposition) Seal(DateTimeOffset start) =>
        Queue.SealWindow(start, () => UtcNow, static item => item.ObservedAt);

    internal (DateTimeOffset End, OperationalObservation[] Items, string Disposition) SealUntil(DateTimeOffset start,
                                                                                                 DateTimeOffset end) =>
        Queue.SealWindow(start, () => end, static item => item.ObservedAt);

    internal static int Elapsed(long start) =>
        (int)Math.Clamp(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0, 86_400_000);
}

internal sealed record OperationalRoute(string Operation);

/// <summary>
/// Carries only the authenticated customer's opaque ID from an authorization
/// point to the telemetry completion. Email addresses and other customer
/// content never enter the telemetry stream.
/// </summary>
internal static class OperationalHealthCustomer
{
    private const string ItemKey = "argus.operational-health.customer";

    internal static void Set(HttpContext context, Guid customerId) => context.Items[ItemKey] = customerId;

    internal static Guid? Get(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out object? value) && value is Guid customerId ? customerId : null;
}

internal static class OperationalHealthRest
{
    internal static async Task ObserveAsync(HttpContext context,
                                            RequestDelegate next,
                                            AppSettings settings,
                                            OperationalHealthObservations observations)
    {
        OperationalRoute? route = context.GetEndpoint()?.Metadata.GetMetadata<OperationalRoute>();
        if (route is null)
        {
            await next(context);
            return;
        }

        BackendObservation attempt = new(observations, TrustedCorrelation(context, settings));
        context.Features.Set(attempt);
        bool escaped = false;
        try
        {
            await next(context);
        }
        catch (Exception exception)
        {
            escaped = true;
            if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
            {
                attempt.Cancel();
            }

            throw;
        }
        finally
        {
            context.Features.Set<BackendObservation>(null);
            int status = escaped && !context.Response.HasStarted ? 500 : context.Response.StatusCode;
            attempt.Complete(route.Operation, status, escaped, OperationalHealthCustomer.Get(context));
        }
    }

    private static string? TrustedCorrelation(HttpContext context, AppSettings settings)
    {
        // A browser or other unauthenticated caller cannot choose the reference.
        if (!context.Request.Headers.TryGetValue(Brand.OperationalHealthCorrelationHeader, out var values) ||
            values.Count != 1 || values[0] is not { Length: 32 } value ||
            !value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            !Trust.ApplicationSecretValid(context, settings))
        {
            return null;
        }

        return value;
    }
}

internal enum ImportMilestone
{
    Inspected,
    Prepared,
    FirstCommit,
    ReceiptReplay,
}

internal sealed class BackendObservation(OperationalHealthObservations sink, string? correlation)
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private bool _provenCommit;
    private bool _cancelled;
    private bool _unknown;
    private string? _operationalFailure;

    internal void Import(ImportMilestone milestone)
    {
        string operation = milestone switch
        {
            ImportMilestone.Inspected => "imports.inspected",
            ImportMilestone.Prepared => "imports.prepared",
            ImportMilestone.FirstCommit => "imports.first_commit",
            ImportMilestone.ReceiptReplay => "imports.receipt_replay",
            _ => throw new ArgumentOutOfRangeException(nameof(milestone)),
        };
        _provenCommit |= milestone is ImportMilestone.FirstCommit or ImportMilestone.ReceiptReplay;
        sink.Record(OperationalHealthNames.BoundaryImportMilestone, operation, OperationalHealthNames.OutcomeSuccess, correlation: correlation);
    }

    internal void CommitUncertain() => _unknown = true;
    internal void Cancel() => _cancelled = true;
    internal static void MarkRequestCancellation(HttpContext? context, Exception exception)
    {
        if (exception is OperationCanceledException && context?.RequestAborted.IsCancellationRequested == true)
        {
            context.Features.Get<BackendObservation>()?.Cancel();
        }
    }

    internal void ParserFailure() => _operationalFailure = "parser_internal";
    internal void ProviderFailure() => _operationalFailure = "provider_internal";

    internal void Complete(string operation, int status, bool escaped, Guid? customerRef = null)
    {
        (string outcome, string? category) = (_provenCommit, _unknown, _cancelled, escaped, status, _operationalFailure) switch
        {
            (true, _, _, true, _, _) or (true, _, _, _, >= 500, _) =>
                (OperationalHealthNames.OutcomeSystemFailure, "post_commit_response"),
            (false, true, _, _, _, _) => (OperationalHealthNames.OutcomeUnknownCompletion, "commit_unconfirmed"),
            (false, _, true, _, _, _) => (OperationalHealthNames.OutcomeCancelled, null),
            (_, _, _, _, _, { } failure) => (OperationalHealthNames.OutcomeSystemFailure, failure),
            (_, _, _, true, _, _) or (_, _, _, _, >= 500, _) => (OperationalHealthNames.OutcomeSystemFailure, "runtime"),
            (_, _, _, _, 401 or 403, _) => (OperationalHealthNames.OutcomeExpectedRefusal, "access"),
            (_, _, _, _, 404 or 409 or 410, _) => (OperationalHealthNames.OutcomeExpectedRefusal, "lifecycle"),
            (_, _, _, _, 429, _) => (OperationalHealthNames.OutcomeExpectedRefusal, "rate_limit"),
            (_, _, _, _, >= 400, _) => (OperationalHealthNames.OutcomeExpectedRefusal, "validation"),
            _ => (OperationalHealthNames.OutcomeSuccess, null),
        };
        int? observedStatus = outcome is OperationalHealthNames.OutcomeCancelled or OperationalHealthNames.OutcomeUnknownCompletion ? null : status;
        sink.Record(OperationalHealthNames.BoundaryBackendRest, operation, outcome, observedStatus, OperationalHealthObservations.Elapsed(_start), category, correlation, customerRef);
    }
}
