using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Monitoring;
using LineGuard.Application.Realtime;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Machines;

public sealed record MachineOverviewDto(MachineDto Machine, TelemetryDto? Latest, int OpenAlerts, bool HasOpenDowntime);

public sealed class MachineService(
    IAppDbContext db,
    PlantRuntimeState runtime,
    IWeighingScaleProvider scales,
    ISignatureService signatures,
    IRealtimeNotifier notifier,
    TimeProvider clock)
{
    public async Task<IReadOnlyList<MachineOverviewDto>> ListAsync(CancellationToken ct)
    {
        var machines = await db.Machines.AsNoTracking().OrderBy(m => m.LineArea).ThenBy(m => m.Code).ToListAsync(ct);
        var openAlerts = await db.AlertEvents.AsNoTracking().Where(a => a.AcknowledgedAtUtc == null)
            .GroupBy(a => a.MachineId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var openDowntime = await db.DowntimeLogs.AsNoTracking().Where(d => d.EndedAtUtc == null)
            .Select(d => d.MachineId).Distinct().ToListAsync(ct);

        return machines.Select(m => new MachineOverviewDto(
            m.ToDto(), runtime.Latest(m.Id), openAlerts.GetValueOrDefault(m.Id), openDowntime.Contains(m.Id))).ToList();
    }

    public async Task<MachineDto> GetAsync(Guid id, CancellationToken ct) =>
        (await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct) ?? throw new NotFoundException("Machine", id)).ToDto();

    public async Task<IReadOnlyList<TelemetryDto>> TelemetryAsync(Guid id, int minutes, CancellationToken ct)
    {
        var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct) ?? throw new NotFoundException("Machine", id);
        var since = clock.GetUtcNow().UtcDateTime.AddMinutes(-Math.Clamp(minutes, 1, 240));
        var logs = await db.SensorLogs.AsNoTracking()
            .Where(s => s.MachineId == id && s.RecordedAtUtc >= since)
            .OrderBy(s => s.RecordedAtUtc)
            .ToListAsync(ct);
        return logs.Select(s => new TelemetryDto(machine.Id, machine.Code, machine.LineArea, s.TemperatureC, s.PressureBar,
            s.ConveyorSpeed, s.State, machine.MaxTempC, machine.MaxPressureBar, s.RecordedAtUtc)).ToList();
    }

    public async Task<ScaleReadingDto> ScaleAsync(Guid id, CancellationToken ct)
    {
        var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, ct) ?? throw new NotFoundException("Machine", id);
        return ScaleReadingDto.From(scales.Read(id), machine.LineArea);
    }

    public async Task<MachineDto> UpdateThresholdsAsync(Guid id, UpdateThresholdsRequest request, CancellationToken ct)
    {
        var machine = await db.Machines.SingleOrDefaultAsync(m => m.Id == id, ct) ?? throw new NotFoundException("Machine", id);
        var signer = signatures.Consume(request.SignatureToken, SignaturePurpose.MASTER_DATA_CHANGE);
        if (signer.Role != UserRole.Admin)
        {
            throw new ForbiddenException("SIGNER_NOT_AUTHORIZED", "Threshold changes must be signed by an administrator.");
        }

        if (request.ConcurrencyToken is { } token) db.SetOriginalConcurrencyToken(machine, token);
        machine.MaxTempC = request.MaxTempC;
        machine.MaxPressureBar = request.MaxPressureBar;
        machine.IdealCycleTimeSec = request.IdealCycleTimeSec;
        await db.SaveChangesAsync(ct);

        var dto = machine.ToDto();
        await notifier.MachineStatusChangedAsync(dto, ct);
        return dto;
    }
}
