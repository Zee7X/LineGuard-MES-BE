using System.Security.Cryptography;
using System.Text;
using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Audit;

/// <summary>
/// Tamper-evident hash chain: RowHash = SHA256(PreviousRowHash + Payload + TimestampUtc).
/// The payload covers every stored column, so editing any field (or deleting/reordering rows) breaks the chain.
/// </summary>
public static class AuditHasher
{
    public static readonly string GenesisHash = new('0', 64);

    /// <summary>Timestamps are truncated to milliseconds so they round-trip identically through every database.</summary>
    public static DateTime NormalizeTimestamp(DateTime utc) =>
        new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

    public static string ComputeRowHash(AuditLog log)
    {
        var payload = string.Join('|',
            log.Id,
            log.UserId?.ToString() ?? string.Empty,
            log.UserRole,
            log.Action,
            log.EntityName,
            log.EntityId,
            log.OldValuesJson ?? string.Empty,
            log.NewValuesJson ?? string.Empty,
            log.IpAddress ?? string.Empty,
            log.DeviceId ?? string.Empty,
            log.CorrelationId ?? string.Empty);
        var timestamp = DateTime.SpecifyKind(log.TimestampUtc, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(log.PreviousHash + payload + timestamp));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

public sealed class AuditService(IAppDbContext db, ICurrentUser currentUser, TimeProvider clock)
{
    /// <summary>Entities a Supervisor may see ("limited" access): shop-floor operations only, no user/security data.</summary>
    public static readonly string[] SupervisorVisibleEntities =
        [nameof(ProductionBatch), nameof(QcInspection), nameof(DowntimeLog), nameof(AlertEvent), nameof(Machine)];

    public async Task<PagedResult<AuditLogDto>> QueryAsync(AuditQuery q, CancellationToken ct)
    {
        var query = db.AuditLogs.AsNoTracking().AsQueryable();
        if (currentUser.Role == UserRole.Supervisor)
        {
            query = query.Where(a => SupervisorVisibleEntities.Contains(a.EntityName));
        }
        if (q.UserId is not null) query = query.Where(a => a.UserId == q.UserId);
        if (!string.IsNullOrWhiteSpace(q.EntityName)) query = query.Where(a => a.EntityName == q.EntityName);
        if (!string.IsNullOrWhiteSpace(q.EntityId)) query = query.Where(a => a.EntityId == q.EntityId);
        if (q.Action is not null) query = query.Where(a => a.Action == q.Action);
        if (q.FromUtc is not null) query = query.Where(a => a.TimestampUtc >= q.FromUtc);
        if (q.ToUtc is not null) query = query.Where(a => a.TimestampUtc < q.ToUtc);

        var page = Math.Max(1, q.Page);
        var size = Math.Clamp(q.PageSize, 1, 200);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(a => a.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return new PagedResult<AuditLogDto>(items.Select(a => a.ToDto()).ToList(), page, size, total);
    }

    public async Task<AuditChainVerificationDto> VerifyChainAsync(CancellationToken ct)
    {
        const int pageSize = 1000;
        var expectedPrevious = AuditHasher.GenesisHash;
        long expectedId = 1;
        long checkedRows = 0;
        long lastId = 0;

        while (true)
        {
            var page = await db.AuditLogs.AsNoTracking().Where(a => a.Id > lastId).OrderBy(a => a.Id).Take(pageSize).ToListAsync(ct);
            if (page.Count == 0) break;

            foreach (var row in page)
            {
                if (row.Id != expectedId)
                    return Broken(row.Id, $"Gap in sequence: expected id {expectedId}, found {row.Id} (rows deleted).");
                if (row.PreviousHash != expectedPrevious)
                    return Broken(row.Id, "PreviousHash does not match the preceding row.");
                if (AuditHasher.ComputeRowHash(row) != row.RowHash)
                    return Broken(row.Id, "RowHash mismatch: row content was modified.");

                expectedPrevious = row.RowHash;
                expectedId++;
                checkedRows++;
                lastId = row.Id;
            }
        }

        return new AuditChainVerificationDto(true, checkedRows, null, null, clock.GetUtcNow().UtcDateTime);

        AuditChainVerificationDto Broken(long id, string reason) =>
            new(false, checkedRows, id, reason, clock.GetUtcNow().UtcDateTime);
    }
}
