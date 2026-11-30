using LineGuard.Domain;

namespace LineGuard.Application.Contracts;

public static class Mapping
{
    public static UserDto ToDto(this User u) => new(u.Id, u.EmployeeId, u.FullName, u.Role, u.IsActive, u.LockoutEndUtc);

    public static MachineDto ToDto(this Machine m) => new(
        m.Id, m.Code, m.Name, m.LineArea, m.MaxTempC, m.MaxPressureBar, m.IdealCycleTimeSec,
        m.Status, m.StatusChangedAtUtc, m.ConcurrencyToken);

    public static BatchSummaryDto ToSummary(this ProductionBatch b, Machine m) => new(
        b.Id, b.OrderNumber, b.BatchCode, b.MachineId, m.Code, m.LineArea, b.ProductCode, b.ProductName,
        b.TargetWeightKg, b.TolerancePct, b.ActualWeightKg, b.VariancePct, b.WeighingResult, b.Status,
        b.ShiftCode, b.CreatedAtUtc, b.WeighedAtUtc, b.ConcurrencyToken);

    public static QcInspectionDto ToDto(this QcInspection q) => new(
        q.Id, q.BatchId, q.PhValue, q.MoisturePct, q.ViscosityCp, q.VisualPass, q.Decision, q.Notes,
        q.InspectorId, q.SignedAtUtc, q.ConcurrencyToken);

    public static DowntimeDto ToDto(this DowntimeLog d, Machine m, DateTime nowUtc) => new(
        d.Id, d.MachineId, m.Code, d.StartedAtUtc, d.EndedAtUtc,
        ((d.EndedAtUtc ?? nowUtc) - d.StartedAtUtc).TotalSeconds,
        d.TriggerState, d.ReasonCategory, d.Notes, d.LoggedBy);

    public static AlertEventDto ToDto(this AlertEvent a, Machine m) => new(
        a.Id, a.MachineId, m.Code, m.LineArea, a.MetricName, a.RecordedValue, a.ThresholdValue, a.Severity,
        a.CreatedAtUtc, a.AcknowledgedBy, a.AcknowledgedAtUtc, a.AcknowledgementNotes);

    public static AuditLogDto ToDto(this AuditLog a) => new(
        a.Id, a.UserId, a.UserRole, a.Action, a.EntityName, a.EntityId, a.OldValuesJson, a.NewValuesJson,
        a.IpAddress, a.DeviceId, a.TimestampUtc, a.PreviousHash, a.RowHash);
}
