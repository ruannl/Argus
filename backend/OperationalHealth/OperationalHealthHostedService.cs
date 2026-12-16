using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace argus.Server.OperationalHealth;

/// <summary>One asynchronous worker for this serving process; it owns all telemetry I/O.</summary>
internal sealed class OperationalHealthHostedService(OperationalHealthSettings settings,
                                                      OperationalHealthStore store,
                                                      IOperationalHealthClock clock,
                                                      OperationalHealthObservations observations,
                                                      OperationalHealthProbes probes,
                                                      ILogger<OperationalHealthHostedService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly TimeSpan _cadence = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _ioBudget = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            long activationBegan = clock.MonotonicMs;
            while (!stoppingToken.IsCancellationRequested && clock.MonotonicMs - activationBegan < OperationalHealthNames.LaunchGrantLifetime.TotalMilliseconds)
            {
                using CancellationTokenSource deadline = Deadline(stoppingToken);
                ActivationOutcome? outcome = null;
                try
                {
                    outcome = await store.ActivateAsync(OperationalHealthNames.ServiceBackend, settings.Instance, settings.LaunchGeneration,
                                                        settings.LaunchEpoch, settings.LaunchProof!, clock.GuardId, clock.UtcNow, clock.MonotonicMs, deadline.Token);
                }
                catch (Exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // The reply may have been lost. Retry only this immutable grant.
                }

                if (outcome?.Status == "active")
                {
                    await WorkerLoopAsync(stoppingToken);
                    return;
                }

                if (outcome is not null && outcome.Status != "unavailable")
                {
                    break;
                }

                await Task.Delay(outcome?.Reason == "qualifying" ? OperationalHealthNames.ClockQualification : _ioBudget, stoppingToken);
            }

            logger.LogWarning("operational_health backend activation unavailable");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            logger.LogWarning("operational_health backend worker unavailable");
        }
    }

    private async Task WorkerLoopAsync(CancellationToken stoppingToken)
    {
        // Acknowledgement starts the coverage floor. Buffered earlier attempts
        // are never presented as covered time, even at equal clock precision.
        DateTimeOffset start = observations.BeginCoverage();
        long startedTick = clock.MonotonicMs;
        long marginMs = (long)OperationalHealthNames.ProducerSealMargin.TotalMilliseconds;
        // Compensate only the first slice's shorter wall window while its end
        // is held behind host wall time for the clock guard allowance.
        long previousTick = startedTick + marginMs;
        long nextProbe = startedTick + 20_000;
        long nextReap = startedTick + 60_000;
        long sequence = 0;
        using PeriodicTimer timer = new(_cadence);
        await probes.RunAsync(observations, stoppingToken);

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            DateTimeOffset end = observations.UtcNow - OperationalHealthNames.ProducerSealMargin;
            (DateTimeOffset _, OperationalObservation[] accepted, string disposition) = observations.SealUntil(start, end);
            long tick = clock.MonotonicMs;
            if (end <= start || end - start > TimeSpan.FromMinutes(5) ||
                Math.Abs((end - start).TotalMilliseconds - (tick - previousTick)) > OperationalHealthNames.ClockDisagreementTolerance.TotalMilliseconds)
            {
                observations.Queue.MarkInterrupted();
            }
            else
            {
                if (tick - previousTick > _cadence.TotalMilliseconds + 2000)
                {
                    disposition = OperationalHealthNames.DispositionPartial;
                }

                if (!await AppendAsync(++sequence, start, end, accepted, disposition, stoppingToken))
                {
                    observations.Queue.MarkInterrupted();
                }
            }

            if (end > start)
            {
                start = end;
                previousTick = tick;
            }

            if (tick >= nextProbe)
            {
                nextProbe = tick + 20_000;
                await probes.RunAsync(observations, stoppingToken);
            }

            if (tick >= nextReap)
            {
                nextReap = tick + 60_000;
                await ReapAsync(stoppingToken);
            }
        }
    }

    private async Task<bool> AppendAsync(long sequence,
                                         DateTimeOffset start,
                                         DateTimeOffset end,
                                         OperationalObservation[] items,
                                         string disposition,
                                         CancellationToken stoppingToken)
    {
        try
        {
            string json = JsonSerializer.Serialize(items, _json);
            string envelope = JsonSerializer.Serialize(new { sequence, start, end, disposition, items }, _json);
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(envelope)));
            using CancellationTokenSource deadline = Deadline(stoppingToken);
            BatchOutcome outcome = await store.AppendBatchAsync(OperationalHealthNames.ServiceBackend, settings.Instance, settings.LaunchEpoch,
                                                                settings.LaunchProof!, sequence, start, end, items.Length, disposition, hash, json,
                                                                clock.GuardId, clock.UtcNow, clock.MonotonicMs, deadline.Token);
            if (outcome.Status is not ("accepted" or "duplicate"))
            {
                string category = outcome.Reason switch
                {
                    "before_activation" => "before_activation",
                    "outside_retention" => "outside_retention",
                    "invalid_observation" => "invalid_observation",
                    "qualifying" or "invalid_bracket" => "clock_unqualified",
                    "forward" or "backward" or "disagreement" or "incident" => "clock_discontinuity",
                    "not_active" => "not_active",
                    _ => "refused",
                };
                logger.LogWarning("operational_health backend slice unavailable category={Category}", category);
            }

            return outcome.Status is "accepted" or "duplicate";
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            // The next slice discloses a gap; never overwrite a possibly committed slice.
            logger.LogWarning("operational_health backend slice unavailable category=store_failure");
            return false;
        }
    }

    private async Task ReapAsync(CancellationToken stoppingToken)
    {
        try
        {
            using CancellationTokenSource deadline = Deadline(stoppingToken);
            await store.ReapAsync(clock.GuardId, clock.UtcNow, clock.MonotonicMs, OperationalHealthNames.MaxReapBatch, deadline.Token);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            // Retention reads enforce the cutoff even if cleanup is delayed.
        }
    }

    private static CancellationTokenSource Deadline(CancellationToken stoppingToken)
    {
        CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(_ioBudget);

        return deadline;
    }
}
