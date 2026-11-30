using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Monitoring;
using LineGuard.Application.Realtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LineGuard.Infrastructure.Hardware;

/// <summary>FR-2.2: polls every machine once per second and streams telemetry.</summary>
public sealed class TelemetryWorker(
    IServiceScopeFactory scopes,
    IOptions<SimulatorOptions> options,
    ILogger<TelemetryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.TelemetryIntervalMs));
        logger.LogInformation("Telemetry worker started ({Interval} ms)", options.Value.TelemetryIntervalMs);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<PlantMonitorService>().TickAsync(stoppingToken);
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
