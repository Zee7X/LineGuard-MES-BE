using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LineGuard.Application.Oee;

/// <summary>
/// FR-3.4 OEE per machine per shift:
///   Availability = Run Time / Planned Production Time
///   Performance  = Ideal Cycle Time x Total Output / Run Time   (output = weighed batches)
///   Quality      = Good Output (QC PASS) / Total Output
///   OEE          = Availability x Performance x Quality
/// For a shift in progress the planned time runs up to "now".
/// </summary>
public sealed class OeeService(IAppDbContext db, IOptions<PlantOptions> plant, TimeProvider clock)
{
    public async Task<OeeDto> CalculateAsync(Guid machineId, DateOnly? date, ShiftCode? shift, CancellationToken ct)
    {
        var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == machineId, ct)
            ?? throw new NotFoundException("Machine", machineId);
        var (d, s) = ResolveShift(date, shift);
        return await CalculateAsync(machine, d, s, ct);
    }

    public async Task<IReadOnlyList<OeeDto>> CalculateAllAsync(DateOnly? date, ShiftCode? shift, CancellationToken ct)
    {
        var (d, s) = ResolveShift(date, shift);
        var machines = await db.Machines.AsNoTracking().OrderBy(m => m.Code).ToListAsync(ct);
        var result = new List<OeeDto>(machines.Count);
        foreach (var m in machines) result.Add(await CalculateAsync(m, d, s, ct));
        return result;
    }

    public (DateOnly Date, ShiftCode Shift) ResolveShift(DateOnly? date, ShiftCode? shift)
    {
        var current = ShiftCalendar.Resolve(clock.GetUtcNow().UtcDateTime, plant.Value.TimeZone);
        return (date ?? current.PlantDate, shift ?? current.Shift);
    }

    private async Task<OeeDto> CalculateAsync(Machine machine, DateOnly date, ShiftCode shift, CancellationToken ct)
    {
        var (start, end) = ShiftCalendar.WindowUtc(date, shift, plant.Value.TimeZone);
        var now = clock.GetUtcNow().UtcDateTime;
        var effectiveEnd = now < end ? now : end;
        var planned = Math.Max(0, (effectiveEnd - start).TotalSeconds);

        var downtimes = await db.DowntimeLogs.AsNoTracking()
            .Where(x => x.MachineId == machine.Id && x.StartedAtUtc < effectiveEnd && (x.EndedAtUtc == null || x.EndedAtUtc > start))
            .Select(x => new { x.StartedAtUtc, x.EndedAtUtc })
            .ToListAsync(ct);
        var downtimeSec = downtimes.Sum(x =>
        {
            var from = x.StartedAtUtc > start ? x.StartedAtUtc : start;
            var to = x.EndedAtUtc is { } e && e < effectiveEnd ? e : effectiveEnd;
            return Math.Max(0, (to - from).TotalSeconds);
        });
        downtimeSec = Math.Min(downtimeSec, planned);
        var runSec = planned - downtimeSec;

        var statuses = await db.ProductionBatches.AsNoTracking()
            .Where(b => b.MachineId == machine.Id && b.WeighedAtUtc != null && b.WeighedAtUtc >= start && b.WeighedAtUtc < effectiveEnd)
            .Select(b => b.Status)
            .ToListAsync(ct);
        var total = statuses.Count;
        var good = statuses.Count(x => x == BatchStatus.PASS);
        var pending = statuses.Count(x => x is BatchStatus.PENDING_QC or BatchStatus.HOLD);

        var availability = planned > 0 ? runSec / planned : 0;
        var performance = runSec > 0 ? Math.Min(1.0, machine.IdealCycleTimeSec * total / runSec) : 0;
        var quality = total > 0 ? (double)good / total : 0;

        return new OeeDto(machine.Id, machine.Code, date, shift, start, end,
            Math.Round(planned, 1), Math.Round(downtimeSec, 1), Math.Round(runSec, 1),
            total, good, pending, machine.IdealCycleTimeSec,
            Math.Round(availability, 4), Math.Round(performance, 4), Math.Round(quality, 4),
            Math.Round(availability * performance * quality, 4));
    }
}
