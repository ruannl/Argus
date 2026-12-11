namespace argus.Server.OperationalHealth;

/// <summary>
/// Activates this backend process once with the launch proof issued before the
/// spawn, then keeps the process-local worker alive. A missing or incompatible
/// telemetry schema never prevents customer startup: activation failure is
/// logged in a fixed category and the host continues.
/// </summary>
public sealed class OperationalHealthHostedService : BackgroundService
{
    private readonly OperationalHealthSettings _settings;
    private readonly OperationalHealthStore _store;
    private readonly IOperationalHealthClock _clock;
    private readonly ILogger _logger;

    public OperationalHealthHostedService(OperationalHealthSettings settings,
                                          OperationalHealthStore store,
                                          IOperationalHealthClock clock,
                                          ILogger<OperationalHealthHostedService> logger)
    {
        _settings = settings;
        _store = store;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ActivationOutcome outcome = await _store.ActivateAsync(
                    OperationalHealthNames.ServiceBackend,
                    _settings.Instance,
                    _settings.LaunchGeneration,
                    _settings.LaunchEpoch,
                    _settings.LaunchProof!,
                    _clock.GuardId,
                    _clock.UtcNow,
                    _clock.MonotonicMs,
                    stoppingToken);

                if (outcome.Status == "active")
                {
                    _logger.LogInformation("operational_health backend activation active");
                    await WorkerLoopAsync(stoppingToken);
                    return;
                }

                if (outcome.Status == "unavailable" && outcome.Reason == "qualifying")
                {
                    await Task.Delay(OperationalHealthNames.ClockQualification, stoppingToken);
                    continue;
                }

                _logger.LogWarning("operational_health backend activation unavailable: {Reason}", outcome.Reason);
                return;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning("operational_health backend activation failed: {Category}", exception.GetType().Name);
        }
    }

    private async Task WorkerLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ReapOutcome outcome = await _store.ReapAsync(
                    _clock.GuardId,
                    _clock.UtcNow,
                    _clock.MonotonicMs,
                    OperationalHealthNames.MaxReapBatch,
                    stoppingToken);
                if (outcome.Status == "unavailable" && outcome.Reason == "qualifying")
                {
                    await Task.Delay(OperationalHealthNames.ClockQualification, stoppingToken);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning("operational_health background reap failed: {Category}", exception.GetType().Name);
            }

            // Observation producers and sealed-slice dispatch arrive with
            // phase 2. The host-owned worker seam exists now so a producer can
            // never run during build, parser or maintenance work.
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
