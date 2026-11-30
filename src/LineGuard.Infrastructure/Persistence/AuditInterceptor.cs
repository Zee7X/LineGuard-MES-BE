using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using LineGuard.Application.Audit;
using LineGuard.Application.Common;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LineGuard.Infrastructure.Persistence;

/// <summary>
/// Runs inside every SaveChanges:
///  * rejects any UPDATE/DELETE of audit rows (append-only, also enforced by DB grants),
///  * converts deletes of ISoftDeletable entities into soft deletes and forbids hard deletes of operational data,
///  * rotates optimistic-concurrency tokens,
///  * appends hash-chained AuditLog rows in the same transaction as the business change.
///
/// Hash-chain writes are serialized with a process-wide lock held until the surrounding transaction ends, so the
/// chain cannot fork. This assumes a single API instance; scale-out requires a DB advisory lock instead.
/// </summary>
public sealed class AuditInterceptor(ICurrentUser currentUser, TimeProvider clock)
    : SaveChangesInterceptor, IDbTransactionInterceptor, IDisposable
{
    private static readonly SemaphoreSlim ChainLock = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly List<AuditLog> _pendingAudit = [];
    private bool _lockHeld;

    // ---------------- SaveChanges ----------------

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is { } ctx) PrepareAsync(ctx, async: false, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } ctx) await PrepareAsync(ctx, async: true, cancellationToken);
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        _pendingAudit.Clear();
        ReleaseIfNoTransaction(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        _pendingAudit.Clear();
        ReleaseIfNoTransaction(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => OnFailed(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        OnFailed(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => OnFailed(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        OnFailed(eventData.Context);
        return Task.CompletedTask;
    }

    // ---------------- Transactions: keep the chain lock until commit/rollback ----------------

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Release();
    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Release();
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Release();
    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Release();
        return Task.CompletedTask;
    }

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => Release();
    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Release();
        return Task.CompletedTask;
    }

    /// <summary>Backstop: a transaction disposed without commit/rollback events still frees the lock at scope end.</summary>
    public void Dispose() => Release();

    // ---------------- Core ----------------

    private async Task PrepareAsync(DbContext ctx, bool async, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var changes = new List<(EntityEntry Entry, AuditAction Action, Dictionary<string, object?>? Old, Dictionary<string, object?>? New)>();

        foreach (var entry in ctx.ChangeTracker.Entries().ToList())
        {
            if (entry.Entity is AuditLog)
            {
                if (entry.State is EntityState.Modified or EntityState.Deleted)
                    throw new InvalidOperationException("Audit logs are append-only and cannot be modified or deleted.");
                continue;
            }

            if (entry.State == EntityState.Deleted)
            {
                if (entry.Entity is ISoftDeletable soft)
                {
                    entry.State = EntityState.Modified;
                    soft.IsDeleted = true;
                    soft.DeletedAtUtc = now;
                    soft.DeletedBy = currentUser.UserId;
                }
                else if (entry.Entity is IAuditable)
                {
                    throw new InvalidOperationException($"Hard delete of {entry.Metadata.ClrType.Name} is not allowed.");
                }
            }

            if (entry.State == EntityState.Modified && entry.Entity is IConcurrencyAware concurrent)
            {
                concurrent.ConcurrencyToken = Guid.NewGuid();
            }

            if (entry.Entity is not IAuditable) continue;

            switch (entry.State)
            {
                case EntityState.Added:
                    changes.Add((entry, AuditAction.INSERT, null, Snapshot(entry, current: true, onlyModified: false)));
                    break;
                case EntityState.Modified:
                    var old = Snapshot(entry, current: false, onlyModified: true);
                    var @new = Snapshot(entry, current: true, onlyModified: true);
                    if (@new.Count == 0) break;
                    var action = entry.Entity is ISoftDeletable { IsDeleted: true } && old.ContainsKey(nameof(ISoftDeletable.IsDeleted))
                        ? AuditAction.SOFT_DELETE
                        : AuditAction.UPDATE;
                    changes.Add((entry, action, old, @new));
                    break;
            }
        }

        if (changes.Count == 0) return;

        if (!_lockHeld)
        {
            if (async) await ChainLock.WaitAsync(ct);
            else ChainLock.Wait(ct);
            _lockHeld = true;
        }

        try
        {
            var last = async
                ? await ctx.Set<AuditLog>().AsNoTracking().OrderByDescending(a => a.Id).Select(a => new { a.Id, a.RowHash }).FirstOrDefaultAsync(ct)
                : ctx.Set<AuditLog>().AsNoTracking().OrderByDescending(a => a.Id).Select(a => new { a.Id, a.RowHash }).FirstOrDefault();

            var nextId = (last?.Id ?? 0) + 1;
            var previousHash = last?.RowHash ?? AuditHasher.GenesisHash;
            var timestamp = AuditHasher.NormalizeTimestamp(now);

            foreach (var (entry, action, old, @new) in changes)
            {
                var log = new AuditLog
                {
                    Id = nextId++,
                    UserId = currentUser.UserId,
                    // No role: either a background job (SYSTEM) or an unauthenticated request such as a failed login.
                    UserRole = currentUser.Role?.ToString() ?? (currentUser.IpAddress is null ? "SYSTEM" : "ANONYMOUS"),
                    Action = action,
                    EntityName = entry.Metadata.ClrType.Name,
                    EntityId = ((IAuditable)entry.Entity).Id.ToString(),
                    OldValuesJson = old is null ? null : JsonSerializer.Serialize(old, JsonOptions),
                    NewValuesJson = @new is null ? null : JsonSerializer.Serialize(@new, JsonOptions),
                    IpAddress = currentUser.IpAddress,
                    DeviceId = currentUser.DeviceId,
                    CorrelationId = currentUser.CorrelationId,
                    TimestampUtc = timestamp,
                    PreviousHash = previousHash,
                    RowHash = string.Empty,
                };
                log.RowHash = AuditHasher.ComputeRowHash(log);
                previousHash = log.RowHash;
                ctx.Set<AuditLog>().Add(log);
                _pendingAudit.Add(log);
            }
        }
        catch
        {
            OnFailed(ctx);
            throw;
        }
    }

    private static Dictionary<string, object?> Snapshot(EntityEntry entry, bool current, bool onlyModified)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in entry.Properties)
        {
            var name = prop.Metadata.Name;
            if (name == nameof(IConcurrencyAware.ConcurrencyToken)) continue;
            if (prop.Metadata.PropertyInfo?.GetCustomAttribute<AuditIgnoreAttribute>() is not null)
            {
                if (onlyModified && prop.IsModified && !Equals(prop.OriginalValue, prop.CurrentValue)) values[name] = "***";
                continue;
            }
            if (onlyModified && (!prop.IsModified || Equals(prop.OriginalValue, prop.CurrentValue))) continue;
            values[name] = current ? prop.CurrentValue : prop.OriginalValue;
        }
        return values;
    }

    private void OnFailed(DbContext? ctx)
    {
        // Audit rows from a failed attempt must not be re-sent on retry.
        if (ctx is not null)
        {
            foreach (var log in _pendingAudit) ctx.Entry(log).State = EntityState.Detached;
        }
        _pendingAudit.Clear();
        ReleaseIfNoTransaction(ctx);
    }

    private void ReleaseIfNoTransaction(DbContext? ctx)
    {
        if (ctx?.Database.CurrentTransaction is null) Release();
    }

    private void Release()
    {
        if (!_lockHeld) return;
        _lockHeld = false;
        ChainLock.Release();
    }
}
