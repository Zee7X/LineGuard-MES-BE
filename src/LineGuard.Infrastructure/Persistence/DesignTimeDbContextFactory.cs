using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace LineGuard.Infrastructure.Persistence;

/// <summary>Used by `dotnet ef migrations add` (PostgreSQL). No real connection is needed to generate migrations.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<LineGuardDbContext>
{
    public LineGuardDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("LINEGUARD_MIGRATIONS_CONNECTION")
            ?? "Host=localhost;Database=lineguard;Username=lineguard_owner";
        var options = new DbContextOptionsBuilder<LineGuardDbContext>().UseNpgsql(connection).Options;
        return new LineGuardDbContext(options, new EphemeralDataProtectionProvider());
    }
}
