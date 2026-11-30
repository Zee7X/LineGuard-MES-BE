using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Monitoring;
using LineGuard.Application.Realtime;
using LineGuard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LineGuard.Infrastructure.Hardware;

/// <summary>FR-2.2: polls every machine once per second and streams telemetry.</summary>
public sealed class TelemetryWorker(
    IServiceScopeFactory scopes,
    PlantActivityTracker activity,
    IOptions<SimulatorOptions> options,
    ILogger<TelemetryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.TelemetryIntervalMs));
        logger.LogInformation("Telemetry worker started ({Interval} ms)", options.Value.TelemetryIntervalMs);
        var nextPurge = DateTime.UtcNow;
        var paused = false;
        do
        {
            var idleAfter = options.Value.IdleAfterMinutes;
            if (idleAfter > 0 && activity.IsIdle(TimeSpan.FromMinutes(idleAfter)))
            {
                if (!paused) logger.LogInformation("No activity for {Minutes} min: simulator paused", idleAfter);
                paused = true;
                continue;
            }
            if (paused) logger.LogInformation("Activity detected: simulator resumed");
            paused = false;

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<PlantMonitorService>().TickAsync(stoppingToken);

                var retention = options.Value.SensorLogRetentionHours;
                if (retention > 0 && DateTime.UtcNow >= nextPurge)
                {
                    nextPurge = DateTime.UtcNow.AddHours(1);
                    var cutoff = DateTime.UtcNow.AddHours(-retention);
                    var deleted = await scope.ServiceProvider.GetRequiredService<LineGuardDbContext>().SensorLogs
                        .Where(s => s.RecordedAtUtc < cutoff).ExecuteDeleteAsync(stoppingToken);
                    if (deleted > 0) logger.LogInformation("Purged {Count} sensor logs older than {Hours} h", deleted, retention);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Telemetry tick failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}

/// <summary>Streams live scale readings (with IsStable flag) to the HMI.</summary>
public sealed class ScaleWorker(
    IWeighingScaleProvider scales,
    PlantRuntimeState runtime,
    IRealtimeNotifier notifier,
    IOptions<SimulatorOptions> options,
    ILogger<ScaleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.ScaleIntervalMs));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                foreach (var machine in runtime.AllLatest)
                {
                    var reading = scales.Read(machine.MachineId);
                    await notifier.ScaleReadingAsync(ScaleReadingDto.From(reading, machine.LineArea), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scale broadcast failed");
            }
        }
    }
}
