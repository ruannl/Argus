using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace argus.Server.OperationalHealth;

/// <summary>
/// Private start and batch ingestion for frontend workers. The credential
/// registry attaches one instance to each credential. Activation also needs
/// agreement with the producer's own assignment; it never selects storage.
/// </summary>
public sealed class OperationalHealthCollector
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
    };

    private readonly OperationalHealthSettings _settings;
    private readonly OperationalHealthStore _store;
    private readonly IOperationalHealthClock _clock;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _requests = new(4, 4);

    public OperationalHealthCollector(OperationalHealthSettings settings,
                                      OperationalHealthStore store,
                                      IOperationalHealthClock clock,
                                      ILogger logger)
    {
        _settings = settings;
        _store = store;
        _clock = clock;
        _logger = logger;
    }

    public void Map(IEndpointRouteBuilder app) => Http.OperationalHealthCollectorEndpoints.Map(app, this);

    internal Task<IResult> StartAsync(HttpContext context, CancellationToken cancellationToken) =>
        CollectAsync(context, true, cancellationToken);

    internal Task<IResult> BatchAsync(HttpContext context, CancellationToken cancellationToken) =>
        CollectAsync(context, false, cancellationToken);

    private async Task<IResult> CollectAsync(HttpContext context, bool start, CancellationToken cancellationToken)
    {
        if (!_settings.CollectorEnabled)
        {
            return Results.NotFound();
        }

        // The private reverse proxy may terminate TLS on this host. Do not
        // accept a caller-provided forwarded-scheme claim as transport proof.
        if (!context.Request.IsHttps &&
            (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address)))
        {
            return Results.NotFound();
        }

        string? instance = Authenticate(context);
        if (instance is null)
        {
            return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (start &&
            (!context.Request.Headers.TryGetValue(Brand.OperationalHealthAssignmentHeader, out var assignments) ||
             assignments.Count != 1 || !string.Equals(assignments[0], $"{_settings.Deployment}:{instance}", StringComparison.Ordinal)))
        {
            // A copied but otherwise coherent credential and grant must not
            // displace the current owner when the serving assignment differs.
            return OutcomeResult("rejected", "assignment_mismatch");
        }

        if (!_requests.Wait(0))
        {
            return Results.Json(new { error = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            byte[]? body = await ReadBoundedAsync(context.Request, deadline.Token);
            if (body is null)
            {
                return Results.Json(new { error = "request_too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            return start
                ? await ActivateAsync(instance, body, deadline.Token)
                : await AppendAsync(instance, body, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new { error = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            _requests.Release();
        }
    }

    private async Task<IResult> ActivateAsync(string instance, byte[] body, CancellationToken cancellationToken)
    {
        StartRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<StartRequest>(body, _jsonOptions);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
        }

        if (request is null
            || request.WireVersion != OperationalHealthOperations.WireVersion
            || request.Generation is null or < 1
            || request.Epoch is null
            || request.Epoch == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Proof)
            || request.Proof.Length > 256)
        {
            return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
        }

        ActivationOutcome outcome;
        try
        {
            outcome = await _store.ActivateAsync(
                OperationalHealthNames.ServiceFrontend,
                instance,
                request.Generation.Value,
                request.Epoch.Value,
                request.Proof,
                _clock.GuardId,
                _clock.UtcNow,
                _clock.MonotonicMs,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning("operational_health collector start failed: {Category}", exception.GetType().Name);
            return Results.Json(new { error = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return OutcomeResult(outcome.Status, outcome.Reason);
    }

    private async Task<IResult> AppendAsync(string instance, byte[] body, CancellationToken cancellationToken)
    {
        BatchRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<BatchRequest>(body, _jsonOptions);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
        }

        string? validation = ValidateBatch(request);
        if (validation is not null)
        {
            return Results.Json(new { error = "invalid_request" }, statusCode: StatusCodes.Status400BadRequest);
        }

        string observationsJson = JsonSerializer.Serialize(request!.Observations, _jsonOptions);
        string payloadHash = Convert.ToHexStringLower(SHA256.HashData(body));

        BatchOutcome outcome;
        try
        {
            outcome = await _store.AppendBatchAsync(
                OperationalHealthNames.ServiceFrontend,
                instance,
                request.Epoch!.Value,
                request.Proof!,
                request.Sequence!.Value,
                request.Start!.Value,
                request.End!.Value,
                request.Count!.Value,
                request.Disposition!,
                payloadHash,
                observationsJson,
                _clock.GuardId,
                _clock.UtcNow,
                _clock.MonotonicMs,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning("operational_health collector batch failed: {Category}", exception.GetType().Name);
            return Results.Json(new { error = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return OutcomeResult(outcome.Status, outcome.Reason);
    }

    private string? Authenticate(HttpContext context)
    {
        string credential = context.Request.Headers[OperationalHealthNames.CredentialHeader].ToString();
        if (string.IsNullOrEmpty(credential))
        {
            return null;
        }

        byte[] providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(credential));
        string? match = null;
        foreach (var entry in _settings.FrontendCredentials)
        {
            byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(entry.Value));
            if (CryptographicOperations.FixedTimeEquals(providedHash, expectedHash))
            {
                match = entry.Key;
            }
        }

        return match;
    }

    private static string? ValidateBatch(BatchRequest? request)
    {
        if (request is null
            || request.WireVersion != OperationalHealthOperations.WireVersion
            || request.Epoch is null
            || request.Epoch == Guid.Empty
            || request.Sequence is null or < 0
            || request.Start is null
            || request.End is null
            || request.End <= request.Start
            || request.Count is null or < 0 or > OperationalHealthNames.MaxObservationsPerSlice
            || request.Observations is null
            || request.Observations.Any(observation => observation is null)
            || request.Observations.Count != request.Count
            || string.IsNullOrWhiteSpace(request.Proof)
            || request.Proof.Length > 256)
        {
            return "invalid";
        }

        if (request.Disposition is not (OperationalHealthNames.DispositionComplete or OperationalHealthNames.DispositionPartial))
        {
            return "invalid_disposition";
        }

        foreach (ObservationRequest observation in request.Observations)
        {
            if (observation.Operation is null or { Length: > 64 }
                || !OperationalHealthOperations.FrontendAccepts(observation.Boundary, observation.Operation)
                || !OperationalHealthOperations.FrontendCategoryFits(observation.Boundary, observation.Outcome, observation.FailureCategory)
                || observation.ObservedAt is null
                || observation.Status is < 100 or > 599
                || observation.DurationMs is < 0 or > 86_400_000
                || (observation.Boundary == OperationalHealthNames.BoundaryFrontendDiagnostic
                    && (observation.Status is not null || observation.DurationMs is not null))
                || (observation.Boundary == OperationalHealthNames.BoundaryHttpProbe && observation.Status is not null)
                || (observation.CustomerRef is not null
                    && observation.Outcome != OperationalHealthNames.OutcomeSystemFailure)
                || (observation.CorrelationRef is not null
                    && (observation.Boundary != OperationalHealthNames.BoundaryFrontendCall ||
                        observation.CorrelationRef.Length != 32 ||
                        observation.CorrelationRef.Any(value => value is not (>= '0' and <= '9' or >= 'a' and <= 'f')))))
            {
                return "invalid_observation";
            }
        }

        return null;
    }

    private static IResult OutcomeResult(string status, string? reason)
    {
        if (status is "accepted" or "duplicate" or "active")
        {
            return Results.Json(new { status }, statusCode: StatusCodes.Status200OK);
        }

        if (status == "unavailable")
        {
            return Results.Json(new { status, reason }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Json(new { status, reason }, statusCode: StatusCodes.Status409Conflict);
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > OperationalHealthNames.MaxBatchBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        while (true)
        {
            int read = await request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > OperationalHealthNames.MaxBatchBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
    }

    private sealed record StartRequest(int? WireVersion, long? Generation, Guid? Epoch, string? Proof);

    private sealed record BatchRequest(int? WireVersion,
                                       Guid? Epoch,
                                       long? Sequence,
                                       DateTimeOffset? Start,
                                       DateTimeOffset? End,
                                       int? Count,
                                       string? Disposition,
                                       string? Proof,
                                       List<ObservationRequest>? Observations);

    private sealed record ObservationRequest(string? Boundary,
                                             string? Operation,
                                             string? Outcome,
                                             int? Status,
                                             int? DurationMs,
                                             string? FailureCategory,
                                             string? CorrelationRef,
                                             Guid? CustomerRef,
                                             DateTimeOffset? ObservedAt);
}
