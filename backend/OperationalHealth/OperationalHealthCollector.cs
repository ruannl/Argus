using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace argus.Server.OperationalHealth;

/// <summary>
/// Private start and batch ingestion for frontend workers. The credential
/// registry attaches one instance to each credential; service, deployment and
/// instance are never accepted from the request body.
/// </summary>
public sealed class OperationalHealthCollector
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
    };

    private readonly OperationalHealthSettings _settings;
    private readonly OperationalHealthStore _store;
    private readonly IOperationalHealthClock _clock;
    private readonly ILogger _logger;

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

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/internal/operational-health/starts", StartAsync);
        app.MapPost("/internal/operational-health/batches", BatchAsync);
    }

    internal async Task<IResult> StartAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!_settings.CollectorEnabled)
        {
            return Results.NotFound();
        }

        string? instance = Authenticate(context);
        if (instance is null)
        {
            return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        byte[]? body = await ReadBoundedAsync(context.Request, cancellationToken);
        if (body is null)
        {
            return Results.Json(new { error = "request_too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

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

    internal async Task<IResult> BatchAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!_settings.CollectorEnabled)
        {
            return Results.NotFound();
        }

        string? instance = Authenticate(context);
        if (instance is null)
        {
            return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        byte[]? body = await ReadBoundedAsync(context.Request, cancellationToken);
        if (body is null)
        {
            return Results.Json(new { error = "request_too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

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
            if (observation.Boundary is not (OperationalHealthNames.BoundaryFrontendOperation
                                             or OperationalHealthNames.BoundaryFrontendCall)
                || observation.Outcome is not (OperationalHealthNames.OutcomeSuccess
                                               or OperationalHealthNames.OutcomeExpectedRefusal
                                               or OperationalHealthNames.OutcomeSystemFailure
                                               or OperationalHealthNames.OutcomeCancelled
                                               or OperationalHealthNames.OutcomeUnknownCompletion)
                || observation.Operation is null
                || !OperationalHealthOperations.Frontend.Contains(observation.Operation)
                || observation.ObservedAt is null
                || observation.Status is < 100 or > 599
                || observation.DurationMs is < 0 or > 86_400_000
                || (observation.FailureCategory is not null
                    && !OperationalHealthOperations.FailureCategories.Contains(observation.FailureCategory))
                || (observation.CorrelationRef is not null
                    && !System.Text.RegularExpressions.Regex.IsMatch(
                        observation.CorrelationRef,
                        "^[A-Za-z0-9_-]{22,128}$")))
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
                                             DateTimeOffset? ObservedAt);
}
