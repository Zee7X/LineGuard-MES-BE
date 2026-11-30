using LineGuard.Domain;

namespace LineGuard.Application.Hardware;

public sealed record MachineSensorReading(
    Guid MachineId,
    double TemperatureC,
    double PressureBar,
    double ConveyorSpeed,
    MachineState State,
    DateTime RecordedAtUtc);

public sealed record ScaleReading(
    Guid MachineId,
    decimal WeightKg,
    bool IsStable,
    DateTime ReadAtUtc);

/// <summary>
/// Abstraction over the machine PLC / sensor bus. The simulator implements it today; a Modbus/OPC-UA driver
/// can replace it without touching business logic.
/// </summary>
public interface IMachineSensorProvider
{
    MachineSensorReading Read(Machine machine);

    /// <summary>
    /// Releases a latched fault/stop after the downtime ticket was resolved (equivalent to a PLC reset).
    /// </summary>
    void Reset(Guid machineId);
}

/// <summary>Abstraction over a hopper / bridge scale (RS-232, Modbus, etc.).</summary>
public interface IWeighingScaleProvider
{
    ScaleReading Read(Guid machineId);
}

public enum AnomalyScenario
{
    OVERHEAT,
    PRESSURE_SPIKE,
    EMERGENCY_STOP,
    CLEAR,
}

/// <summary>Demo/QA controls, only available when the simulator is the active hardware provider.</summary>
public interface ISimulatorControl
{
    void InjectAnomaly(Guid machineId, AnomalyScenario scenario);
    void PlaceLoad(Guid machineId, decimal weightKg);
    void ClearLoad(Guid machineId);
}
