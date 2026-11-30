using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Security;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Hardware;

/// <summary>FR-2.4 demo/QA controls. Only usable while the simulator is the active hardware provider.</summary>
public sealed class SimulatorService(
    IAppDbContext db,
    IWeighingScaleProvider scales,
    ISecurityEventLogger securityLog,
    ISimulatorControl? control = null)
{
    private ISimulatorControl Control =>
        control ?? throw new BusinessRuleException("SIMULATOR_DISABLED", "Simulator controls are not available with physical hardware.");

    public async Task InjectAnomalyAsync(InjectAnomalyRequest request, CancellationToken ct)
    {
        var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == request.MachineId, ct)
            ?? throw new NotFoundException("Machine", request.MachineId);
        Control.InjectAnomaly(machine.Id, request.Scenario);
        securityLog.Log("SIMULATOR_ANOMALY", $"Scenario {request.Scenario} injected on {machine.Code}.");
    }

    /// <summary>Simulates material placed on the hopper scale (explicit weight, or batch target ± random deviation).</summary>
    public async Task<ScaleReadingDto> PlaceLoadAsync(PlaceLoadRequest request, CancellationToken ct)
    {
        var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == request.MachineId, ct)
            ?? throw new NotFoundException("Machine", request.MachineId);

        var weight = request.WeightKg;
        if (weight is null)
        {
            var batch = await db.ProductionBatches.AsNoTracking().SingleOrDefaultAsync(b => b.Id == request.BatchId, ct)
                ?? throw new NotFoundException("Batch", request.BatchId!);
            // Gaussian deviation (sigma 0.8%) so most loads are within a typical ±2% tolerance and some are not.
            var u1 = 1.0 - Random.Shared.NextDouble();
            var u2 = Random.Shared.NextDouble();
            var gaussian = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            weight = batch.TargetWeightKg * (1m + (decimal)(gaussian * 0.008));
        }

        Control.PlaceLoad(machine.Id, weight.Value);
        return ScaleReadingDto.From(scales.Read(machine.Id), machine.LineArea);
    }

    public async Task ClearLoadAsync(Guid machineId, CancellationToken ct)
    {
        _ = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == machineId, ct) ?? throw new NotFoundException("Machine", machineId);
        Control.ClearLoad(machineId);
    }
}
