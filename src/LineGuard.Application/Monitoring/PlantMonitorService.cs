using System.Collections.Concurrent;
using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Realtime;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace LineGuard.Application.Monitoring;

/// <summary>
/// Tracks real user activity (API calls, live hub connections) so the simulator can pause while nobody is using
/// the system. Keep-alive pings must not count, otherwise a serverless database never scales to zero.
/// </summary>
public sealed class PlantActivityTracker(TimeProvider clock)
{
    private long _lastActivityTicks = clock.GetUtcNow().UtcTicks;
    private int _liveConnections;

    public void Touch() => Interlocked.Exchange(ref _lastActivityTicks, clock.GetUtcNow().UtcTicks);
    public void Connected() { Interlocked.Increment(ref _liveConnections); Touch(); }
    public void Disconnected() { Interlocked.Decrement(ref _liveConnections); Touch(); }

    public bool IsIdle(TimeSpan after) =>
        Volatile.Read(ref _liveConnections) <= 0 &&
        clock.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastActivityTicks) > after.Ticks;
}

/// <summary>Process-wide runtime state shared by the telemetry worker and the API.</summary>
public sealed class PlantRuntimeState
{
    private readonly ConcurrentDictionary<Guid, TelemetryDto> _latest = new();
    private readonly ConcurrentDictionary<(Guid MachineId, string Metric), AlertSeverity> _activeExcursions = new();

    public TelemetryDto? Latest(Guid machineId) => _latest.TryGetValue(machineId, out var t) ? t : null;
    public IReadOnlyCollection<TelemetryDto> AllLatest => _latest.Values.ToList();
    internal void SetLatest(TelemetryDto t) => _latest[t.MachineId] = t;

    internal AlertSeverity? ActiveExcursion(Guid machineId, string metric) =>
        _activeExcursions.TryGetValue((machineId, metric), out var s) ? s : null;

    internal void SetExcursion(Guid machineId, string metric, AlertSeverity? severity)
    {
        if (severity is null) _activeExcursions.TryRemove((machineId, metric), out _);
        else _activeExcursions[(machineId, metric)] = severity.Value;
    }
}

/// <summary>
/// Processes one telemetry tick: persists sensor logs, tracks machine state transitions, opens downtime
/// tickets automatically (FR-5.1) and raises threshold alerts (FR-3.3).
/// </summary>
public sealed class PlantMonitorService(
    IAppDbContext db,
    IMachineSensorProvider sensors,
    IRealtimeNotifier notifier,
    PlantRuntimeState state,
    ILogger<PlantMonitorService> logger,
    TimeProvider clock)
{
    public const string MetricTemperature = "Temperature";
    public const string MetricPressure = "Pressure";

    /// <summary>Values must fall this far below the threshold before a new alert can fire (hysteresis).</summary>
    private const double ResetRatio = 0.98;
    /// <summary>Excursions above threshold x this ratio are CRITICAL.</summary>
    private const double CriticalRatio = 1.05;

    private static readonly MachineState[] DowntimeStates = [MachineState.FAULT, MachineState.STOPPED];

    public async Task TickAsync(CancellationToken ct)
    {
        var machines = await db.Machines.ToListAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var newAlerts = new List<(AlertEvent Alert, Machine Machine)>();
        var statusChanges = new List<Machine>();
        var downtimeEvents = new List<(DowntimeLog Log, Machine Machine)>();
        var telemetry = new List<TelemetryDto>(machines.Count);

        foreach (var machine in machines)
        {
            var reading = sensors.Read(machine);
            db.SensorLogs.Add(new SensorLog
            {
                MachineId = machine.Id,
                TemperatureC = reading.TemperatureC,
                PressureBar = reading.PressureBar,
                ConveyorSpeed = reading.ConveyorSpeed,
                State = reading.State,
                RecordedAtUtc = reading.RecordedAtUtc,
            });

            if (reading.State != machine.Status)
            {
                var previous = machine.Status;
                machine.Status = reading.State;
                machine.StatusChangedAtUtc = reading.RecordedAtUtc;
                statusChanges.Add(machine);
                logger.LogInformation("Machine {MachineCode} state {Previous} -> {Current}", machine.Code, previous, reading.State);

                if (DowntimeStates.Contains(reading.State))
                {
                    var alreadyOpen = await db.DowntimeLogs.AnyAsync(d => d.MachineId == machine.Id && d.EndedAtUtc == null, ct);
                    if (!alreadyOpen)
                    {
                        var log = new DowntimeLog { MachineId = machine.Id, StartedAtUtc = reading.RecordedAtUtc, TriggerState = reading.State };
                        db.DowntimeLogs.Add(log);
                        downtimeEvents.Add((log, machine));
                    }
                }
            }

            CheckThreshold(machine, MetricTemperature, reading.TemperatureC, machine.MaxTempC, now, newAlerts);
            CheckThreshold(machine, MetricPressure, reading.PressureBar, machine.MaxPressureBar, now, newAlerts);

            var dto = new TelemetryDto(machine.Id, machine.Code, machine.LineArea, reading.TemperatureC, reading.PressureBar,
                reading.ConveyorSpeed, reading.State, machine.MaxTempC, machine.MaxPressureBar, reading.RecordedAtUtc);
            state.SetLatest(dto);
            telemetry.Add(dto);
        }

        await db.SaveChangesAsync(ct);

        foreach (var t in telemetry) await notifier.TelemetryAsync(t, ct);
        foreach (var m in statusChanges) await notifier.MachineStatusChangedAsync(m.ToDto(), ct);
        foreach (var (log, m) in downtimeEvents) await notifier.DowntimeUpdatedAsync(log.ToDto(m, now), ct);
        foreach (var (alert, m) in newAlerts)
        {
            logger.LogWarning("ALERT {Severity} {MachineCode} {Metric}={Value} (threshold {Threshold})",
                alert.Severity, m.Code, alert.MetricName, alert.RecordedValue, alert.ThresholdValue);
            await notifier.AlertAsync(alert.ToDto(m), ct);
        }
    }

    private void CheckThreshold(Machine machine, string metric, double value, double max, DateTime now,
        List<(AlertEvent, Machine)> newAlerts)
    {
        var active = state.ActiveExcursion(machine.Id, metric);
        if (value > max)
        {
            var severity = value > max * CriticalRatio ? AlertSeverity.CRITICAL : AlertSeverity.WARNING;
            // Fire once per excursion, and again only when it escalates from WARNING to CRITICAL.
            if (active is null || (active == AlertSeverity.WARNING && severity == AlertSeverity.CRITICAL))
            {
                var alert = new AlertEvent
                {
                    MachineId = machine.Id,
                    MetricName = metric,
                    RecordedValue = Math.Round(value, 2),
                    ThresholdValue = max,
                    Severity = severity,
                    CreatedAtUtc = now,
                };
                db.AlertEvents.Add(alert);
                newAlerts.Add((alert, machine));
                state.SetExcursion(machine.Id, metric, severity);
            }
        }
        else if (active is not null && value < max * ResetRatio)
        {
            state.SetExcursion(machine.Id, metric, null);
        }
    }
}
