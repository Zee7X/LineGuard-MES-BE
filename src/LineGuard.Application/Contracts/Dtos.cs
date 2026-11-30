using LineGuard.Application.Hardware;
using LineGuard.Application.Security;
using LineGuard.Domain;

namespace LineGuard.Application.Contracts;

// ---------- Auth ----------
public sealed record LoginRequest(string EmployeeId, string Password, ShiftCode? Shift, string? DeviceId);
public sealed record RefreshRequest(string RefreshToken, string? DeviceId);
public sealed record LogoutRequest(string RefreshToken);
public sealed record VerifySignatureRequest(string Password, SignaturePurpose Purpose, string? EmployeeId);

public sealed record UserDto(Guid Id, string EmployeeId, string FullName, UserRole Role, bool IsActive, DateTime? LockoutEndUtc);
public sealed record SessionUserDto(Guid Id, string EmployeeId, string FullName, UserRole Role, ShiftCode? Shift);
public sealed record AuthResponse(
    string AccessToken,
    DateTime AccessTokenExpiresAtUtc,
    string RefreshToken,
    DateTime RefreshTokenExpiresAtUtc,
    SessionUserDto User);
public sealed record SignatureResponse(string SignatureToken, DateTime ExpiresAtUtc, Guid SignerId, string SignerName, UserRole SignerRole);

// ---------- Users ----------
public sealed record CreateUserRequest(string EmployeeId, string FullName, string Password, UserRole Role);
public sealed record UpdateUserRequest(string FullName, UserRole Role, bool IsActive);
public sealed record ResetPasswordRequest(string NewPassword);

// ---------- Machines & telemetry ----------
public sealed record MachineDto(
    Guid Id, string Code, string Name, string LineArea,
    double MaxTempC, double MaxPressureBar, double IdealCycleTimeSec,
    MachineState Status, DateTime? StatusChangedAtUtc, Guid ConcurrencyToken);

public sealed record UpdateThresholdsRequest(
    double MaxTempC, double MaxPressureBar, double IdealCycleTimeSec, string SignatureToken, Guid? ConcurrencyToken);

public sealed record TelemetryDto(
    Guid MachineId, string MachineCode, string LineArea,
    double TemperatureC, double PressureBar, double ConveyorSpeed,
    MachineState State, double MaxTempC, double MaxPressureBar, DateTime RecordedAtUtc);

public sealed record ScaleReadingDto(Guid MachineId, string LineArea, decimal WeightKg, bool IsStable, DateTime ReadAtUtc)
{
    public static ScaleReadingDto From(ScaleReading r, string lineArea) => new(r.MachineId, lineArea, r.WeightKg, r.IsStable, r.ReadAtUtc);
}

public sealed record InjectAnomalyRequest(Guid MachineId, AnomalyScenario Scenario);
public sealed record PlaceLoadRequest(Guid MachineId, decimal? WeightKg, Guid? BatchId);

// ---------- OEE ----------
public sealed record OeeDto(
    Guid MachineId, string MachineCode, DateOnly Date, ShiftCode Shift,
    DateTime WindowStartUtc, DateTime WindowEndUtc,
    double PlannedProductionTimeSec, double DowntimeSec, double RunTimeSec,
    int TotalOutput, int GoodOutput, int PendingQcOutput, double IdealCycleTimeSec,
    double Availability, double Performance, double Quality, double Oee);

// ---------- Batches ----------
public sealed record CreateBatchRequest(Guid MachineId, string ProductCode, decimal TargetWeightKg, decimal TolerancePct);

public sealed record WeightOverrideRequest(string SignatureToken, string Reason);
public sealed record CaptureWeightRequest(WeightOverrideRequest? Override, Guid? ConcurrencyToken);

public sealed record BatchSummaryDto(
    Guid Id, string OrderNumber, string? BatchCode, Guid MachineId, string MachineCode, string LineArea,
    string ProductCode, string ProductName, decimal TargetWeightKg, decimal TolerancePct,
    decimal? ActualWeightKg, decimal? VariancePct, WeighingResult? WeighingResult, BatchStatus Status,
    ShiftCode ShiftCode, DateTime CreatedAtUtc, DateTime? WeighedAtUtc, Guid ConcurrencyToken);

public sealed record BatchDetailDto(
    BatchSummaryDto Batch, Guid CreatedBy, Guid? WeighedBy, Guid? OverrideBy, string? OverrideReason, QcInspectionDto? Qc);

public sealed record ProductDto(string Code, string Name, decimal WipStockKg);

// ---------- QC ----------
public sealed record QcInspectionDto(
    Guid Id, Guid BatchId, double? PhValue, double? MoisturePct, double? ViscosityCp, bool? VisualPass,
    QcDecision Decision, string? Notes, Guid? InspectorId, DateTime? SignedAtUtc, Guid ConcurrencyToken);

public sealed record QcPendingDto(BatchSummaryDto Batch, QcInspectionDto Inspection);

public sealed record QcInspectRequest(
    double? PhValue, double? MoisturePct, double? ViscosityCp, bool VisualPass,
    QcDecision Decision, string? Notes, string SignatureToken, Guid? ConcurrencyToken);

// ---------- Downtime & alerts ----------
public sealed record DowntimeDto(
    Guid Id, Guid MachineId, string MachineCode, DateTime StartedAtUtc, DateTime? EndedAtUtc, double DurationSec,
    MachineState TriggerState, DowntimeReason? ReasonCategory, string? Notes, Guid? LoggedBy);

public sealed record ResolveDowntimeRequest(DowntimeReason ReasonCategory, string Notes);

public sealed record AlertEventDto(
    Guid Id, Guid MachineId, string MachineCode, string LineArea, string MetricName, double RecordedValue, double ThresholdValue,
    AlertSeverity Severity, DateTime CreatedAtUtc, Guid? AcknowledgedBy, DateTime? AcknowledgedAtUtc, string? AcknowledgementNotes);

public sealed record AcknowledgeAlertRequest(string Notes);

// ---------- Reports ----------
public sealed record DowntimeParetoItem(DowntimeReason? Reason, int Count, double TotalSec);

public sealed record ShiftReportDto(
    string PlantName, DateOnly Date, ShiftCode Shift, DateTime WindowStartUtc, DateTime WindowEndUtc, DateTime GeneratedAtUtc,
    int TotalBatches, decimal TotalActualWeightKg, int PassCount, int HoldCount, int RejectCount, int PendingQcCount,
    double RejectPct, IReadOnlyList<OeeDto> Oee, IReadOnlyList<DowntimeParetoItem> DowntimePareto,
    IReadOnlyList<DowntimeDto> LongestDowntimes, IReadOnlyList<AlertEventDto> CriticalAlerts,
    IReadOnlyList<BatchSummaryDto> Batches);

// ---------- Audit ----------
public sealed record AuditLogDto(
    long Id, Guid? UserId, string UserRole, AuditAction Action, string EntityName, string EntityId,
    string? OldValuesJson, string? NewValuesJson, string? IpAddress, string? DeviceId, DateTime TimestampUtc,
    string PreviousHash, string RowHash);

public sealed record AuditQuery(
    Guid? UserId, string? EntityName, string? EntityId, AuditAction? Action,
    DateTime? FromUtc, DateTime? ToUtc, int Page = 1, int PageSize = 50);

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public sealed record AuditChainVerificationDto(bool IsValid, long CheckedRows, long? FirstBrokenId, string? Reason, DateTime VerifiedAtUtc);
