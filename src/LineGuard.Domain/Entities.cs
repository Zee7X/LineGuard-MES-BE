namespace LineGuard.Domain;

public class User : Entity, IAuditable
{
    public required string EmployeeId { get; set; }
    public required string FullName { get; set; }

    [AuditIgnore]
    public required string PasswordHash { get; set; }

    public UserRole Role { get; set; }
    public bool IsActive { get; set; } = true;
    public int FailedLoginCount { get; set; }
    public DateTime? LockoutEndUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? PasswordChangedAtUtc { get; set; }
}

public class RefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public required string TokenHash { get; set; }
    public Guid FamilyId { get; set; }
    public ShiftCode? ShiftCode { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedReason { get; set; }
    public string? ReplacedByTokenHash { get; set; }
    public string? CreatedByIp { get; set; }
    public string? DeviceId { get; set; }

    public User? User { get; set; }

    public bool IsActive(DateTime nowUtc) => RevokedAtUtc is null && ExpiresAtUtc > nowUtc;
}

public class Machine : Entity, IAuditable
{
    public required string Code { get; set; }
    public required string Name { get; set; }
    /// <summary>Production line code, e.g. "L01". Used for SignalR groups and Lot IDs.</summary>
    public required string LineArea { get; set; }
    public double MaxTempC { get; set; }
    public double MaxPressureBar { get; set; }
    public double NominalTempC { get; set; }
    public double NominalPressureBar { get; set; }
    public double NominalSpeed { get; set; }
    /// <summary>Ideal time to produce one batch, used by OEE Performance.</summary>
    public double IdealCycleTimeSec { get; set; }
    public MachineState Status { get; set; } = MachineState.RUNNING;
    public DateTime? StatusChangedAtUtc { get; set; }
}

public class SensorLog
{
    public long Id { get; set; }
    public Guid MachineId { get; set; }
    public double TemperatureC { get; set; }
    public double PressureBar { get; set; }
    public double ConveyorSpeed { get; set; }
    public MachineState State { get; set; }
    public DateTime RecordedAtUtc { get; set; }
}

public class Product : Entity, IAuditable
{
    public required string Code { get; set; }
    public required string Name { get; set; }
    /// <summary>Work-in-process raw material stock available for this product (kg).</summary>
    public decimal WipStockKg { get; set; }

    /// <summary>Confidential formulation notes. Encrypted at rest via ASP.NET Core Data Protection.</summary>
    [AuditIgnore]
    public string? FormulationNotes { get; set; }
}

public class ProductionBatch : Entity, IAuditable, ISoftDeletable
{
    /// <summary>Production order number, assigned on creation (PO-YYYYMMDD-SEQ).</summary>
    public required string OrderNumber { get; set; }
    /// <summary>Lot ID, assigned when the weight is captured (LOT-YYYYMMDD-LINE-SEQ).</summary>
    public string? BatchCode { get; set; }
    public Guid MachineId { get; set; }
    public required string ProductCode { get; set; }
    public required string ProductName { get; set; }
    public decimal TargetWeightKg { get; set; }
    public decimal TolerancePct { get; set; }
    public decimal? ActualWeightKg { get; set; }
    public decimal? VariancePct { get; set; }
    public WeighingResult? WeighingResult { get; set; }
    public BatchStatus Status { get; set; } = BatchStatus.PENDING_WEIGHING;
    public ShiftCode ShiftCode { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public Guid? WeighedBy { get; set; }
    public DateTime? WeighedAtUtc { get; set; }
    public ShiftCode? WeighedShiftCode { get; set; }
    public Guid? OverrideBy { get; set; }
    public string? OverrideReason { get; set; }

    public bool IsDeleted { get; set; }
    public DateTime? DeletedAtUtc { get; set; }
    public Guid? DeletedBy { get; set; }

    public Machine? Machine { get; set; }
    public QcInspection? QcInspection { get; set; }

    public bool IsLocked => Status is BatchStatus.PASS or BatchStatus.REJECT or BatchStatus.CANCELLED;
}

public class QcInspection : Entity, IAuditable
{
    public Guid BatchId { get; set; }
    public double? PhValue { get; set; }
    public double? MoisturePct { get; set; }
    public double? ViscosityCp { get; set; }
    public bool? VisualPass { get; set; }
    public QcDecision Decision { get; set; } = QcDecision.PENDING;
    public string? Notes { get; set; }
    public Guid? InspectorId { get; set; }
    public DateTime? SignedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ProductionBatch? Batch { get; set; }

    public bool IsLocked => Decision is QcDecision.PASS or QcDecision.REJECT;
}

public class DowntimeLog : Entity, IAuditable
{
    public Guid MachineId { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public MachineState TriggerState { get; set; }
    public DowntimeReason? ReasonCategory { get; set; }
    public string? Notes { get; set; }
    public Guid? LoggedBy { get; set; }

    public Machine? Machine { get; set; }
}

public class AlertEvent : Entity, IAuditable
{
    public Guid MachineId { get; set; }
    public required string MetricName { get; set; }
    public double RecordedValue { get; set; }
    public double ThresholdValue { get; set; }
    public AlertSeverity Severity { get; set; }
    public Guid? AcknowledgedBy { get; set; }
    public DateTime? AcknowledgedAtUtc { get; set; }
    public string? AcknowledgementNotes { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public Machine? Machine { get; set; }
}

/// <summary>Append-only, hash-chained audit record. Never updated or deleted.</summary>
public class AuditLog
{
    public long Id { get; set; }
    public Guid? UserId { get; set; }
    public required string UserRole { get; set; }
    public AuditAction Action { get; set; }
    public required string EntityName { get; set; }
    public required string EntityId { get; set; }
    public string? OldValuesJson { get; set; }
    public string? NewValuesJson { get; set; }
    public string? IpAddress { get; set; }
    public string? DeviceId { get; set; }
    public string? CorrelationId { get; set; }
    public DateTime TimestampUtc { get; set; }
    public required string PreviousHash { get; set; }
    public required string RowHash { get; set; }
}
