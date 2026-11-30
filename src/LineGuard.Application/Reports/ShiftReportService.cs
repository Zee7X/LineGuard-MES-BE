using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Oee;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LineGuard.Application.Reports;

public enum ReportFormat
{
    Pdf,
    Csv,
}

public interface IShiftReportExporter
{
    ReportFormat Format { get; }
    string ContentType { get; }
    string FileExtension { get; }
    byte[] Export(ShiftReportDto report);
}

/// <summary>FR-7.1 shift summary: batches, weights, rejects, downtime Pareto, OEE and critical alarms.</summary>
public sealed class ShiftReportService(
    IAppDbContext db,
    OeeService oee,
    IEnumerable<IShiftReportExporter> exporters,
    IOptions<PlantOptions> plant,
    TimeProvider clock)
{
    public async Task<ShiftReportDto> BuildAsync(DateOnly? date, ShiftCode? shift, CancellationToken ct)
    {
        var (d, s) = oee.ResolveShift(date, shift);
        var (start, end) = ShiftCalendar.WindowUtc(d, s, plant.Value.TimeZone);
        var now = clock.GetUtcNow().UtcDateTime;

        var batches = await db.ProductionBatches.AsNoTracking().Include(b => b.Machine)
            .Where(b => b.WeighedAtUtc != null && b.WeighedAtUtc >= start && b.WeighedAtUtc < end)
            .ToListAsync(ct);
        batches = batches.OrderBy(b => b.WeighedAtUtc).ToList();

        var downtimes = await db.DowntimeLogs.AsNoTracking().Include(x => x.Machine)
            .Where(x => x.StartedAtUtc < end && (x.EndedAtUtc == null || x.EndedAtUtc > start))
            .ToListAsync(ct);
        var downtimeDtos = downtimes.Select(x => x.ToDto(x.Machine!, now)).ToList();

        var critical = await db.AlertEvents.AsNoTracking().Include(a => a.Machine)
            .Where(a => a.Severity == AlertSeverity.CRITICAL && a.CreatedAtUtc >= start && a.CreatedAtUtc < end)
            .ToListAsync(ct);

        var total = batches.Count;
        var rejects = batches.Count(b => b.Status == BatchStatus.REJECT);
        var pareto = downtimeDtos
            .GroupBy(x => x.ReasonCategory)
            .Select(g => new DowntimeParetoItem(g.Key, g.Count(), Math.Round(g.Sum(x => x.DurationSec), 1)))
            .OrderByDescending(x => x.TotalSec)
            .ToList();

        return new ShiftReportDto(
            plant.Value.Name, d, s, start, end, now,
            total,
            batches.Sum(b => b.ActualWeightKg ?? 0),
            batches.Count(b => b.Status == BatchStatus.PASS),
            batches.Count(b => b.Status == BatchStatus.HOLD),
            rejects,
            batches.Count(b => b.Status == BatchStatus.PENDING_QC),
            total > 0 ? Math.Round(100.0 * rejects / total, 2) : 0,
            await oee.CalculateAllAsync(d, s, ct),
            pareto,
            downtimeDtos.OrderByDescending(x => x.DurationSec).Take(10).ToList(),
            critical.OrderBy(a => a.CreatedAtUtc).Select(a => a.ToDto(a.Machine!)).ToList(),
            batches.Select(b => b.ToSummary(b.Machine!)).ToList());
    }

    public async Task<(byte[] Content, string ContentType, string FileName)> ExportAsync(
        DateOnly? date, ShiftCode? shift, ReportFormat format, CancellationToken ct)
    {
        var report = await BuildAsync(date, shift, ct);
        var exporter = exporters.SingleOrDefault(e => e.Format == format)
            ?? throw new BusinessRuleException("UNSUPPORTED_FORMAT", "Unsupported report format.");
        var fileName = $"shift-report-{report.Date:yyyyMMdd}-S{(int)report.Shift}.{exporter.FileExtension}";
        return (exporter.Export(report), exporter.ContentType, fileName);
    }
}
