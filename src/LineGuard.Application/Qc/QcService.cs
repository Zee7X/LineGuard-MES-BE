using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Realtime;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Qc;

public sealed class QcService(
    IAppDbContext db,
    ICurrentUser currentUser,
    ISignatureService signatures,
    ISecurityEventLogger securityLog,
    IRealtimeNotifier notifier)
{
    public async Task<IReadOnlyList<QcPendingDto>> PendingAsync(CancellationToken ct)
    {
        var rows = await db.QcInspections.AsNoTracking()
            .Include(q => q.Batch).ThenInclude(b => b!.Machine)
            .Where(q => q.Decision == QcDecision.PENDING || q.Decision == QcDecision.HOLD)
            .ToListAsync(ct);
        return rows
            .OrderBy(q => q.Batch!.WeighedAtUtc)
            .Select(q => new QcPendingDto(q.Batch!.ToSummary(q.Batch!.Machine!), q.ToDto()))
            .ToList();
    }

    /// <summary>FR-6.2/6.3: records test results and the signed release decision. PASS/REJECT are final.</summary>
    public async Task<QcPendingDto> InspectAsync(Guid batchId, QcInspectRequest request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var inspection = await db.QcInspections
            .Include(q => q.Batch).ThenInclude(b => b!.Machine)
            .SingleOrDefaultAsync(q => q.BatchId == batchId, ct)
            ?? throw new NotFoundException("QC inspection for batch", batchId);
        var batch = inspection.Batch!;

        if (request.ConcurrencyToken is { } token) db.SetOriginalConcurrencyToken(inspection, token);

        if (inspection.IsLocked || batch.IsLocked)
        {
            throw new ConflictException("QC_LOCKED", "QC decision is final and the batch record is read-only.");
        }
        if (batch.Status is not (BatchStatus.PENDING_QC or BatchStatus.HOLD))
        {
            throw new ConflictException("BATCH_NOT_READY", "Batch is not waiting for QC.");
        }

        // Segregation of duties: whoever produced, weighed or overrode the batch cannot release it.
        if (batch.CreatedBy == userId || batch.WeighedBy == userId || batch.OverrideBy == userId)
        {
            securityLog.Log("SOD_VIOLATION", $"User attempted to inspect batch {batch.BatchCode} they produced.", userId, currentUser.EmployeeId, critical: true);
            throw new ForbiddenException("SEGREGATION_OF_DUTIES", "You cannot release QC for a batch you produced or weighed.");
        }

        var signer = signatures.Consume(request.SignatureToken, SignaturePurpose.QC_DECISION);
        if (signer.UserId != userId)
        {
            throw new ForbiddenException("SIGNER_MISMATCH", "The QC decision must be signed by the inspector submitting it.");
        }

        inspection.PhValue = request.PhValue;
        inspection.MoisturePct = request.MoisturePct;
        inspection.ViscosityCp = request.ViscosityCp;
        inspection.VisualPass = request.VisualPass;
        inspection.Notes = request.Notes?.Trim();
        inspection.Decision = request.Decision;
        inspection.InspectorId = userId;
        inspection.SignedAtUtc = signer.SignedAtUtc;
        batch.Status = request.Decision switch
        {
            QcDecision.PASS => BatchStatus.PASS,
            QcDecision.HOLD => BatchStatus.HOLD,
            QcDecision.REJECT => BatchStatus.REJECT,
            _ => throw new BusinessRuleException("INVALID_DECISION", "Decision must be PASS, HOLD or REJECT."),
        };

        await db.SaveChangesAsync(ct);

        var summary = batch.ToSummary(batch.Machine!);
        await notifier.BatchStatusUpdatedAsync(summary, ct);
        return new QcPendingDto(summary, inspection.ToDto());
    }
}
