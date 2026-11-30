using System.Collections.Concurrent;
using LineGuard.Application.Hardware;
using LineGuard.Domain;
using Microsoft.Extensions.Options;

namespace LineGuard.Infrastructure.Hardware;

public sealed class SimulatorOptions
{
    public const string Section = "Simulator";
    /// <summary>Runs the background telemetry/scale workers.</summary>
    public bool Enabled { get; set; } = true;
    public int TelemetryIntervalMs { get; set; } = 1000;
    public int ScaleIntervalMs { get; set; } = 500;
    /// <summary>Time a placed load fluctuates (±0.05 kg) before the scale reports STABLE.</summary>
    public double ScaleSettleSeconds { get; set; } = 2;
    /// <summary>
    /// Raw telemetry older than this is purged hourly (0 = keep forever). SensorLogs are high-volume measurements,
    /// not GMP records; batches, downtime, alerts, QC and the audit trail are never deleted.
    /// </summary>
    public int SensorLogRetentionHours { get; set; }
    /// <summary>
    /// Pause telemetry ticks (and therefore all database traffic) after this many minutes without API calls or live
    /// connections (0 = always run). Lets a serverless database such as Neon suspend while the API stays awake.
    /// </summary>
    public int IdleAfterMinutes { get; set; }
}

/// <summary>
/// In-memory plant simulator implementing the hardware abstractions: machine sensors with mean-reverting noise,
/// anomaly scenarios with latched faults, and hopper scales that settle after a short fluctuation.
/// </summary>
public sealed class SimulatedPlant(IOptions<SimulatorOptions> options, TimeProvider clock)
    : IMachineSensorProvider, IWeighingScaleProvider, ISimulatorControl
{
    private const decimal ScaleJitterKg = 0.05m;

    private sealed class MachineSim
    {
        public double Temp;
        public double Pressure;
        public double Speed;
        public AnomalyScenario? Anomaly;
        public MachineState? Latched;
    }

    private sealed record ScaleLoad(decimal WeightKg, DateTime PlacedAtUtc);

    private readonly ConcurrentDictionary<Guid, MachineSim> _machines = new();
    private readonly ConcurrentDictionary<Guid, ScaleLoad> _scales = new();

    public MachineSensorReading Read(Machine machine)
    {
        var sim = _machines.GetOrAdd(machine.Id, _ => new MachineSim
        {
            Temp = machine.NominalTempC,
            Pressure = machine.NominalPressureBar,
            Speed = machine.NominalSpeed,
        });

        lock (sim)
        {
            var targetTemp = machine.NominalTempC;
            var targetPressure = machine.NominalPressureBar;
            var targetSpeed = machine.NominalSpeed;
            var follow = 0.15;

            switch (sim.Anomaly)
            {
                case AnomalyScenario.OVERHEAT:
                    targetTemp = machine.MaxTempC * 1.08;
                    break;
                case AnomalyScenario.PRESSURE_SPIKE:
                    targetPressure = machine.MaxPressureBar * 1.25;
                    follow = 0.5;
                    break;
                case AnomalyScenario.EMERGENCY_STOP:
                    sim.Latched ??= MachineState.STOPPED;
                    break;
            }

            if (sim.Latched is not null)
            {
                // Stopped machine: conveyor halts and process values decay towards idle levels.
                targetSpeed = 0;
                if (sim.Anomaly is not AnomalyScenario.OVERHEAT) targetTemp = machine.NominalTempC * 0.8;
                if (sim.Anomaly is not AnomalyScenario.PRESSURE_SPIKE) targetPressure = machine.NominalPressureBar * 0.3;
            }

            sim.Temp += (targetTemp - sim.Temp) * follow + Noise(machine.NominalTempC * 0.004);
            sim.Pressure += (targetPressure - sim.Pressure) * follow + Noise(machine.NominalPressureBar * 0.01);
            sim.Speed += (targetSpeed - sim.Speed) * 0.3 + (targetSpeed > 0 ? Noise(machine.NominalSpeed * 0.01) : 0);
            sim.Speed = Math.Max(0, sim.Speed);

            if (sim.Latched is null && sim.Pressure > machine.MaxPressureBar * 1.1)
            {
                sim.Latched = MachineState.FAULT; // over-pressure trip
            }

            var state = sim.Latched
                ?? (sim.Temp > machine.MaxTempC || sim.Pressure > machine.MaxPressureBar ? MachineState.WARNING : machine.Status switch
                {
                    MachineState.MAINTENANCE => MachineState.MAINTENANCE,
                    _ => MachineState.RUNNING,
                });

            return new MachineSensorReading(machine.Id, Math.Round(sim.Temp, 2), Math.Round(sim.Pressure, 3),
                Math.Round(sim.Speed, 2), state, clock.GetUtcNow().UtcDateTime);
        }
    }

    public void Reset(Guid machineId)
    {
        if (!_machines.TryGetValue(machineId, out var sim)) return;
        lock (sim)
        {
            sim.Latched = null;
            sim.Anomaly = null;
        }
    }

    public void InjectAnomaly(Guid machineId, AnomalyScenario scenario)
    {
        var sim = _machines.GetOrAdd(machineId, _ => new MachineSim());
        lock (sim)
        {
            // CLEAR removes the stimulus; a latched FAULT/STOP still requires the downtime ticket to be resolved.
            sim.Anomaly = scenario == AnomalyScenario.CLEAR ? null : scenario;
        }
    }

    public ScaleReading Read(Guid machineId)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!_scales.TryGetValue(machineId, out var load)) return new ScaleReading(machineId, 0m, true, now);

        var settled = (now - load.PlacedAtUtc).TotalSeconds >= options.Value.ScaleSettleSeconds;
        if (settled) return new ScaleReading(machineId, load.WeightKg, true, now);

        var jitter = (decimal)(Random.Shared.NextDouble() * 2 - 1) * ScaleJitterKg;
        return new ScaleReading(machineId, Math.Round(load.WeightKg + jitter, 3), false, now);
    }

    public void PlaceLoad(Guid machineId, decimal weightKg) =>
        _scales[machineId] = new ScaleLoad(Math.Round(weightKg, 3), clock.GetUtcNow().UtcDateTime);

    public void ClearLoad(Guid machineId) => _scales.TryRemove(machineId, out _);

    private static double Noise(double amplitude) => (Random.Shared.NextDouble() * 2 - 1) * amplitude;
}
