using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Realtime;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Downtime;

public sealed class DowntimeService(
    IAppDbContext db,
    ICurrentUser currentUser,
    IMachineSensorProvider sensors,
    IRealtimeNotifier notifier,
    TimeProvider clock)
{
    public async Task<IReadOnlyList<DowntimeDto>> ListAsync(bool? open, Guid? machineId, int take, CancellationToken ct)
    {
        var query = db.DowntimeLogs.AsNoTracking().Include(d => d.Machine).AsQueryable();
        if (open == true) query = query.Where(d => d.EndedAtUtc == null);
        if (open == false) query = query.Where(d => d.EndedAtUtc != null);
        if (machineId is not null) query = query.Where(d => d.MachineId == machineId);
        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await query.OrderByDescending(d => d.StartedAtUtc).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
        return rows.Select(d => d.ToDto(d.Machine!, now)).ToList();
    }

    /// <summary>
    /// FR-5.2: closes the ticket with a mandatory root cause. Only then is the machine released back to RUNNING.
    /// </summary>
    public async Task<DowntimeDto> ResolveAsync(Guid id, ResolveDowntimeRequest request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var log = await db.DowntimeLogs.Include(d => d.Machine).SingleOrDefaultAsync(d => d.Id == id, ct)
            ?? throw new NotFoundException("Downtime", id);
        if (log.EndedAtUtc is not null)
        {
            throw new ConflictException("DOWNTIME_ALREADY_RESOLVED", "This downtime ticket is already closed.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        log.EndedAtUtc = now;
        log.ReasonCategory = request.ReasonCategory;
        log.Notes = request.Notes.Trim();
        log.LoggedBy = userId;
        await db.SaveChangesAsync(ct);

        // Equivalent of a PLC fault reset; the next telemetry tick reports RUNNING.
        sensors.Reset(log.MachineId);

        var dto = log.ToDto(log.Machine!, now);
        await notifier.DowntimeUpdatedAsync(dto, ct);
        return dto;
    }
}
