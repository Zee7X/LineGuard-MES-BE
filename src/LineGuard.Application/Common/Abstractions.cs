using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace LineGuard.Application.Common;

/// <summary>Identity and request context of the caller. Background jobs run as the SYSTEM user.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    Guid? UserId { get; }
    string? EmployeeId { get; }
    UserRole? Role { get; }
    ShiftCode? Shift { get; }
    string? IpAddress { get; }
    string? DeviceId { get; }
    string? CorrelationId { get; }

    Guid RequireUserId() => UserId ?? throw new AuthenticationFailedException("UNAUTHENTICATED", "Authentication is required.");
}

public interface IAppDbContext
{
    DbSet<User> Users { get; }
    DbSet<RefreshToken> RefreshTokens { get; }
    DbSet<Machine> Machines { get; }
    DbSet<SensorLog> SensorLogs { get; }
    DbSet<Product> Products { get; }
    DbSet<ProductionBatch> ProductionBatches { get; }
    DbSet<QcInspection> QcInspections { get; }
    DbSet<DowntimeLog> DowntimeLogs { get; }
    DbSet<AlertEvent> AlertEvents { get; }
    DbSet<AuditLog> AuditLogs { get; }

    DatabaseFacade Database { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>Applies a client-supplied concurrency token so a stale client gets a 409.</summary>
    void SetOriginalConcurrencyToken<T>(T entity, Guid token) where T : class, IConcurrencyAware;
}

public sealed class PlantOptions
{
    public const string Section = "Plant";
    public string Name { get; set; } = "LineGuard Plant";
    public string Address { get; set; } = string.Empty;
    /// <summary>IANA or Windows time zone id used for shift boundaries and Lot IDs.</summary>
    public string TimeZoneId { get; set; } = "Asia/Jakarta";

    public TimeZoneInfo TimeZone => TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
}

public sealed class SecurityOptions
{
    public const string Section = "Security";
    public int MaxFailedLoginAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    public int SignatureTokenSeconds { get; set; } = 120;
}

public sealed class JwtOptions
{
    public const string Section = "Jwt";
    public string Issuer { get; set; } = "LineGuard.Api";
    public string Audience { get; set; } = "LineGuard.Clients";
    /// <summary>HS256 key, at least 256 bits. Supplied via user-secrets / environment, never committed.</summary>
    public string SigningKey { get; set; } = string.Empty;
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenHours { get; set; } = 8;
}
