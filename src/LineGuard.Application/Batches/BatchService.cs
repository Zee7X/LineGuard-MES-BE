using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Realtime;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LineGuard.Application.Batches;

public sealed class BatchService(
    IAppDbContext db,
    ICurrentUser currentUser,
    IWeighingScaleProvider scales,
    ISignatureService signatures,
    IRealtimeNotifier notifier,
    IOptions<PlantOptions> plant,
    ILogger<BatchService> logger,
    TimeProvider clock)
{
    private const int MaxSequenceRetries = 3;

    public async Task<IReadOnlyList<ProductDto>> ProductsAsync(CancellationToken ct) =>
        await db.Products.AsNoTracking().OrderBy(p => p.Code).Select(p => new ProductDto(p.Code, p.Name, p.WipStockKg)).ToListAsync(ct);

    public async Task<IReadOnlyList<BatchSummaryDto>> ListAsync(BatchStatus? status, Guid? machineId, int take, CancellationToken ct)
    {
        var query = db.ProductionBatches.AsNoTracking().Include(b => b.Machine).AsQueryable();
        if (status is not null) query = query.Where(b => b.Status == status);
        if (machineId is not null) query = query.Where(b => b.MachineId == machineId);
        var rows = await query.OrderByDescending(b => b.CreatedAtUtc).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
        return rows.Select(b => b.ToSummary(b.Machine!)).ToList();
    }

    public async Task<BatchDetailDto> GetAsync(Guid id, CancellationToken ct)
    {
        var b = await db.ProductionBatches.AsNoTracking().Include(x => x.Machine).Include(x => x.QcInspection)
            .SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new NotFoundException("Batch", id);
        return new BatchDetailDto(b.ToSummary(b.Machine!), b.CreatedBy, b.WeighedBy, b.OverrideBy, b.OverrideReason, b.QcInspection?.ToDto());
    }

    public async Task<BatchSummaryDto> CreateAsync(CreateBatchRequest request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var machine = await db.Machines.SingleOrDefaultAsync(m => m.Id == request.MachineId, ct)
            ?? throw new NotFoundException("Machine", request.MachineId);
        var productCode = request.ProductCode.Trim().ToUpperInvariant();
        var product = await db.Products.SingleOrDefaultAsync(p => p.Code == productCode, ct)
            ?? throw new NotFoundException("Product", productCode);

        var now = clock.GetUtcNow().UtcDateTime;
        var zone = plant.Value.TimeZone;
        var shift = currentUser.Shift ?? ShiftCalendar.Resolve(now, zone).Shift;
        var prefix = $"PO-{ShiftCalendar.PlantDate(now, zone):yyyyMMdd}-";

        var batch = new ProductionBatch
        {
            OrderNumber = string.Empty,
            MachineId = machine.Id,
            ProductCode = product.Code,
            ProductName = product.Name,
            TargetWeightKg = request.TargetWeightKg,
            TolerancePct = request.TolerancePct,
            ShiftCode = shift,
            CreatedBy = userId,
            CreatedAtUtc = now,
        };
        db.ProductionBatches.Add(batch);

        await SaveWithSequenceRetryAsync(async () =>
        {
            var seq = await db.ProductionBatches.IgnoreQueryFilters().CountAsync(b => b.OrderNumber.StartsWith(prefix), ct) + 1;
            batch.OrderNumber = $"{prefix}{seq:D4}";
        }, useTransaction: false, ct);

        var dto = batch.ToSummary(machine);
        await notifier.BatchStatusUpdatedAsync(dto, ct);
        return dto;
    }

    /// <summary>
    /// FR-4.2/4.3/4.4: reads the scale server-side (clients never send the weight), validates tolerance,
    /// assigns the Lot ID, deducts WIP stock and opens the QC ticket in one database transaction.
    /// </summary>
    public async Task<BatchSummaryDto> CaptureWeightAsync(Guid batchId, CaptureWeightRequest request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var batch = await db.ProductionBatches.Include(b => b.Machine).SingleOrDefaultAsync(b => b.Id == batchId, ct)
            ?? throw new NotFoundException("Batch", batchId);
        if (request.ConcurrencyToken is { } token) db.SetOriginalConcurrencyToken(batch, token);

        if (batch.Status != BatchStatus.PENDING_WEIGHING)
        {
            throw new ConflictException("BATCH_ALREADY_WEIGHED", "This batch has already been weighed and is locked.");
        }

        var reading = scales.Read(batch.MachineId);
        if (reading.WeightKg <= 0)
        {
            throw new BusinessRuleException("SCALE_EMPTY", "No load detected on the scale.");
        }
        if (!reading.IsStable)
        {
            throw new ConflictException("SCALE_NOT_STABLE", "Scale reading is not stable yet. Wait for STABLE before capturing.");
        }

        var actual = Math.Round(reading.WeightKg, 3);
        var variance = Math.Round((actual - batch.TargetWeightKg) / batch.TargetWeightKg * 100m, 3);
        var withinTolerance = Math.Abs(variance) <= batch.TolerancePct;

        if (!withinTolerance)
        {
            if (request.Override is null)
            {
                logger.LogWarning("Batch {OrderNumber} weight {Actual} kg out of tolerance ({Variance}%)", batch.OrderNumber, actual, variance);
                var ex = new BusinessRuleException("OUT_OF_TOLERANCE",
                    $"Weight variance {variance:0.###}% exceeds tolerance ±{batch.TolerancePct:0.###}%. Supervisor override is required.");
                ex.Extensions["status"] = "OUT_OF_TOLERANCE";
                ex.Extensions["actualWeightKg"] = actual;
                ex.Extensions["variancePct"] = variance;
                ex.Extensions["tolerancePct"] = batch.TolerancePct;
                throw ex;
            }

            var signer = signatures.Consume(request.Override.SignatureToken, SignaturePurpose.WEIGHT_OVERRIDE);
            if (signer.Role != UserRole.Supervisor)
            {
                throw new ForbiddenException("SIGNER_NOT_AUTHORIZED", "Tolerance overrides must be signed by a supervisor.");
            }
            batch.OverrideBy = signer.UserId;
            batch.OverrideReason = request.Override.Reason.Trim();
        }

        var product = await db.Products.SingleOrDefaultAsync(p => p.Code == batch.ProductCode, ct)
            ?? throw new NotFoundException("Product", batch.ProductCode);
        if (product.WipStockKg < actual)
        {
            throw new ConflictException("MATERIAL_SHORTAGE", $"Insufficient WIP stock for {product.Code} ({product.WipStockKg:0.###} kg available).");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var zone = plant.Value.TimeZone;
        var machine = batch.Machine!;
        var lotPrefix = $"LOT-{ShiftCalendar.PlantDate(now, zone):yyyyMMdd}-{machine.LineArea}-";

        batch.ActualWeightKg = actual;
        batch.VariancePct = variance;
        batch.WeighingResult = withinTolerance ? WeighingResult.WITHIN_TOLERANCE : WeighingResult.OUT_OF_TOLERANCE_OVERRIDDEN;
        batch.Status = BatchStatus.PENDING_QC;
        batch.WeighedBy = userId;
        batch.WeighedAtUtc = now;
        batch.WeighedShiftCode = currentUser.Shift ?? ShiftCalendar.Resolve(now, zone).Shift;
        product.WipStockKg -= actual;
        db.QcInspections.Add(new QcInspection { BatchId = batch.Id, Decision = QcDecision.PENDING, CreatedAtUtc = now });

        await SaveWithSequenceRetryAsync(async () =>
        {
            var seq = await db.ProductionBatches.IgnoreQueryFilters()
                .CountAsync(b => b.BatchCode != null && b.BatchCode.StartsWith(lotPrefix), ct) + 1;
            batch.BatchCode = $"{lotPrefix}{seq:D4}";
        }, useTransaction: true, ct);

        logger.LogInformation("Batch {OrderNumber} captured as {LotId}: {Actual} kg ({Variance}%) {Result}",
            batch.OrderNumber, batch.BatchCode, actual, variance, batch.WeighingResult);
        var dto = batch.ToSummary(machine);
        await notifier.BatchStatusUpdatedAsync(dto, ct);
        return dto;
    }

    public async Task CancelAsync(Guid batchId, CancellationToken ct)
    {
        var batch = await db.ProductionBatches.Include(b => b.Machine).SingleOrDefaultAsync(b => b.Id == batchId, ct)
            ?? throw new NotFoundException("Batch", batchId);
        if (batch.Status != BatchStatus.PENDING_WEIGHING)
        {
            throw new ConflictException("BATCH_NOT_DRAFT", "Only production orders that have not been weighed can be cancelled.");
        }
        batch.Status = BatchStatus.CANCELLED;
        db.ProductionBatches.Remove(batch); // converted to a soft delete by the persistence layer
        await db.SaveChangesAsync(ct);
        await notifier.BatchStatusUpdatedAsync(batch.ToSummary(batch.Machine!), ct);
    }

    /// <summary>
    /// Assigns a per-day sequence number and saves. A unique index protects the sequence; on a collision with a
    /// concurrent request the sequence is recomputed and the save retried.
    /// </summary>
    private async Task SaveWithSequenceRetryAsync(Func<Task> assignSequence, bool useTransaction, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var tx = useTransaction ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                await assignSequence();
                await db.SaveChangesAsync(ct);
                if (tx is not null) await tx.CommitAsync(ct);
                return;
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException && attempt < MaxSequenceRetries)
            {
                if (tx is not null) await tx.RollbackAsync(ct);
                logger.LogWarning(ex, "Sequence collision, retrying (attempt {Attempt})", attempt);
            }
        }
    }
}
