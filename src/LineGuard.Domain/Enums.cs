namespace LineGuard.Domain;

public enum UserRole
{
    Operator,
    QcInspector,
    Supervisor,
    PlantManager,
    Admin,
}

public enum ShiftCode
{
    Shift1 = 1, // 07:00 - 15:00
    Shift2 = 2, // 15:00 - 23:00
    Shift3 = 3, // 23:00 - 07:00 (next day)
}

public enum MachineState
{
    RUNNING,
    IDLE,
    WARNING,
    FAULT,
    STOPPED,
    MAINTENANCE,
}

public enum BatchStatus
{
    /// <summary>Production order created, waiting for weight capture.</summary>
    PENDING_WEIGHING,
    /// <summary>Weight captured and locked, waiting for QC.</summary>
    PENDING_QC,
    PASS,
    HOLD,
    REJECT,
    /// <summary>Draft cancelled before processing (soft delete).</summary>
    CANCELLED,
}

public enum WeighingResult
{
    WITHIN_TOLERANCE,
    OUT_OF_TOLERANCE_OVERRIDDEN,
}

public enum QcDecision
{
    PENDING,
    PASS,
    HOLD,
    REJECT,
}

public enum DowntimeReason
{
    MECHANICAL,
    ELECTRICAL,
    MATERIAL_SHORTAGE,
    CHANGEOVER,
    CLEANING_CIP,
    QUALITY_ISSUE,
}

public enum AlertSeverity
{
    WARNING,
    CRITICAL,
}

public enum AuditAction
{
    INSERT,
    UPDATE,
    SOFT_DELETE,
}
