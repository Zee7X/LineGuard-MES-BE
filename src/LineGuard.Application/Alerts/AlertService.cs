using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Realtime;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Alerts;

public sealed class AlertService(IAppDbContext db, ICurrentUser currentUser, IRealtimeNotifier notifier, TimeProvider clock)
{
    public async Task<IReadOnlyList<AlertEventDto>> ListAsync(bool? unacknowledged, Guid? machineId, int take, CancellationToken ct)
    {
        var query = db.AlertEvents.AsNoTracking().Include(a => a.Machine).AsQueryable();
        if (unacknowledged == true) query = query.Where(a => a.AcknowledgedAtUtc == null);
        if (machineId is not null) query = query.Where(a => a.MachineId == machineId);
        var rows = await query.OrderByDescending(a => a.CreatedAtUtc).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
        return rows.Select(a => a.ToDto(a.Machine!)).ToList();
    }

    public async Task<AlertEventDto> AcknowledgeAsync(Guid id, AcknowledgeAlertRequest request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var alert = await db.AlertEvents.Include(a => a.Machine).SingleOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new NotFoundException("Alert", id);
        if (alert.AcknowledgedAtUtc is not null)
        {
            throw new ConflictException("ALERT_ALREADY_ACKNOWLEDGED", "This alert has already been acknowledged.");
        }

        alert.AcknowledgedBy = userId;
        alert.AcknowledgedAtUtc = clock.GetUtcNow().UtcDateTime;
        alert.AcknowledgementNotes = request.Notes.Trim();
        await db.SaveChangesAsync(ct);

        var dto = alert.ToDto(alert.Machine!);
        await notifier.AlertAsync(dto, ct);
        return dto;
    }
}
