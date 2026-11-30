using LineGuard.Application.Common;
using LineGuard.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace LineGuard.Infrastructure.Persistence;

public sealed class LineGuardDbContext(DbContextOptions<LineGuardDbContext> options, IDataProtectionProvider dataProtection)
    : DbContext(options), IAppDbContext, IDataProtectionKeyContext
{
    public const string FormulationProtectorPurpose = "LineGuard.Product.Formulation.v1";

    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<SensorLog> SensorLogs => Set<SensorLog>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductionBatch> ProductionBatches => Set<ProductionBatch>();
    public DbSet<QcInspection> QcInspections => Set<QcInspection>();
    public DbSet<DowntimeLog> DowntimeLogs => Set<DowntimeLog>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    /// <summary>Data Protection key ring, used when the host has no persistent disk (DataProtection:PersistToDatabase).</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    /// <summary>
    /// The model captures the Data Protection provider (formulation encryption), so the model cache is keyed per provider.
    /// </summary>
    internal object ModelCacheDiscriminator => dataProtection;

    public void SetOriginalConcurrencyToken<T>(T entity, Guid token) where T : class, IConcurrencyAware =>
        Entry(entity).Property(e => e.ConcurrencyToken).OriginalValue = token;

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.EmployeeId).IsUnique();
            e.Property(x => x.EmployeeId).HasMaxLength(32);
            e.Property(x => x.FullName).HasMaxLength(120);
            e.Property(x => x.PasswordHash).HasMaxLength(256);
        });

        b.Entity<RefreshToken>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.FamilyId);
            e.HasIndex(x => x.UserId);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.Property(x => x.ReplacedByTokenHash).HasMaxLength(64);
            e.Property(x => x.RevokedReason).HasMaxLength(32);
            e.Property(x => x.CreatedByIp).HasMaxLength(64);
            e.Property(x => x.DeviceId).HasMaxLength(64);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Machine>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Code).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.LineArea).HasMaxLength(16);
        });

        b.Entity<SensorLog>(e =>
        {
            e.HasIndex(x => new { x.MachineId, x.RecordedAtUtc }).IsDescending(false, true);
            e.HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
        });

        var formulationProtector = dataProtection.CreateProtector(FormulationProtectorPurpose);
        b.Entity<Product>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Code).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.WipStockKg).HasPrecision(18, 3);
            // Application-level encryption at rest (AES-256-GCM via Data Protection).
            e.Property(x => x.FormulationNotes).HasConversion(
                v => v == null ? null : formulationProtector.Protect(v),
                v => v == null ? null : formulationProtector.Unprotect(v));
        });

        b.Entity<ProductionBatch>(e =>
        {
            e.HasIndex(x => x.OrderNumber).IsUnique();
            e.HasIndex(x => x.BatchCode).IsUnique();
            e.HasIndex(x => new { x.MachineId, x.WeighedAtUtc });
            e.HasIndex(x => x.Status);
            e.Property(x => x.OrderNumber).HasMaxLength(32);
            e.Property(x => x.BatchCode).HasMaxLength(40);
            e.Property(x => x.ProductCode).HasMaxLength(32);
            e.Property(x => x.ProductName).HasMaxLength(120);
            e.Property(x => x.OverrideReason).HasMaxLength(500);
            e.Property(x => x.TargetWeightKg).HasPrecision(18, 3);
            e.Property(x => x.ActualWeightKg).HasPrecision(18, 3);
            e.Property(x => x.TolerancePct).HasPrecision(9, 3);
            e.Property(x => x.VariancePct).HasPrecision(9, 3);
            e.HasOne(x => x.Machine).WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.QcInspection).WithOne(x => x.Batch).HasForeignKey<QcInspection>(x => x.BatchId).OnDelete(DeleteBehavior.Restrict);
            e.HasQueryFilter(x => !x.IsDeleted);
        });

        b.Entity<QcInspection>(e =>
        {
            e.HasIndex(x => x.BatchId).IsUnique();
            e.HasIndex(x => x.Decision);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.HasQueryFilter(x => !x.Batch!.IsDeleted);
        });

        b.Entity<DowntimeLog>(e =>
        {
            e.HasIndex(x => new { x.MachineId, x.StartedAtUtc });
            e.Property(x => x.Notes).HasMaxLength(500);
            e.HasOne(x => x.Machine).WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AlertEvent>(e =>
        {
            e.HasIndex(x => new { x.MachineId, x.CreatedAtUtc });
            e.HasIndex(x => x.AcknowledgedAtUtc);
            e.Property(x => x.MetricName).HasMaxLength(32);
            e.Property(x => x.AcknowledgementNotes).HasMaxLength(500);
            e.HasOne(x => x.Machine).WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<AuditLog>(e =>
        {
            // Ids are assigned by the audit interceptor under a lock so the hash chain order is deterministic.
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.TimestampUtc);
            e.HasIndex(x => new { x.EntityName, x.EntityId });
            e.HasIndex(x => x.UserId);
            e.Property(x => x.UserRole).HasMaxLength(32);
            e.Property(x => x.EntityName).HasMaxLength(64);
            e.Property(x => x.EntityId).HasMaxLength(64);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.DeviceId).HasMaxLength(64);
            e.Property(x => x.CorrelationId).HasMaxLength(64);
            e.Property(x => x.PreviousHash).HasMaxLength(64);
            e.Property(x => x.RowHash).HasMaxLength(64);
        });

        foreach (var entityType in b.Model.GetEntityTypes())
        {
            var clr = entityType.ClrType;
            if (typeof(IConcurrencyAware).IsAssignableFrom(clr))
            {
                b.Entity(clr).Property(nameof(IConcurrencyAware.ConcurrencyToken)).IsConcurrencyToken();
            }

            foreach (var property in entityType.GetProperties())
            {
                var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                if (type.IsEnum)
                {
                    // Enums stored as readable strings: robust to reordering and readable in audits/SQL.
                    var converterType = typeof(EnumToStringConverter<>).MakeGenericType(type);
                    property.SetValueConverter((ValueConverter)Activator.CreateInstance(converterType, [null])!);
                    property.SetMaxLength(32);
                }
                else if (type == typeof(DateTime) && Database.IsSqlite())
                {
                    // SQLite has no timezone-aware type; values are always written as UTC.
                    property.SetValueConverter(property.ClrType == typeof(DateTime) ? UtcConverter : NullableUtcConverter);
                }
            }
        }
    }

    private static readonly ValueConverter<DateTime, DateTime> UtcConverter =
        new(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private static readonly ValueConverter<DateTime?, DateTime?> NullableUtcConverter =
        new(v => v, v => v == null ? v : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
}

internal sealed class LineGuardModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        context is LineGuardDbContext lg
            ? (context.GetType(), lg.ModelCacheDiscriminator, designTime)
            : (object)(context.GetType(), designTime);
}
