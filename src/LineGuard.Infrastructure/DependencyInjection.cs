using LineGuard.Application.Common;
using LineGuard.Application.Hardware;
using LineGuard.Application.Reports;
using LineGuard.Application.Security;
using LineGuard.Infrastructure.Hardware;
using LineGuard.Infrastructure.Persistence;
using LineGuard.Infrastructure.Reports;
using LineGuard.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace LineGuard.Infrastructure;

public enum DatabaseProvider
{
    PostgreSQL,
    Sqlite,
}

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<PlantOptions>(config.GetSection(PlantOptions.Section));
        services.Configure<SecurityOptions>(config.GetSection(SecurityOptions.Section));
        services.Configure<JwtOptions>(config.GetSection(JwtOptions.Section));
        services.Configure<SimulatorOptions>(config.GetSection(SimulatorOptions.Section));

        services.AddHttpContextAccessor();
        services.AddMemoryCache();

        // Data Protection: AES-256-GCM authenticated encryption for application-level secrets at rest.
        var dp = services.AddDataProtection()
            .SetApplicationName("LineGuard.MES")
            .UseCryptographicAlgorithms(new AuthenticatedEncryptorConfiguration
            {
                EncryptionAlgorithm = EncryptionAlgorithm.AES_256_GCM,
                ValidationAlgorithm = ValidationAlgorithm.HMACSHA256,
            });
        var keysPath = config["DataProtection:KeysPath"];
        if (config.GetValue("DataProtection:PersistToDatabase", false))
        {
            // Containers without a persistent disk (e.g. free cloud tiers): keep the key ring in the database so
            // encrypted data survives restarts. Prefer a file/KMS key store with OS ACLs in a real plant.
            dp.PersistKeysToDbContext<LineGuardDbContext>();
        }
        else if (!string.IsNullOrWhiteSpace(keysPath))
        {
            dp.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        }

        var provider = config.GetValue("Database:Provider", DatabaseProvider.PostgreSQL);
        var connectionString = config.GetConnectionString("LineGuard")
            ?? throw new InvalidOperationException("ConnectionStrings:LineGuard is not configured.");

        services.AddScoped<AuditInterceptor>();
        services.AddDbContext<LineGuardDbContext>((sp, options) =>
        {
            if (provider == DatabaseProvider.Sqlite) options.UseSqlite(connectionString);
            else options.UseNpgsql(connectionString);
            options.AddInterceptors(sp.GetRequiredService<AuditInterceptor>());
            options.ReplaceService<IModelCacheKeyFactory, LineGuardModelCacheKeyFactory>();
        });
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<LineGuardDbContext>());
        services.AddScoped<DbSeeder>();

        services.AddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddSingleton<ISessionRevocationList, MemorySessionRevocationList>();
        services.AddScoped<ICurrentUser, HttpCurrentUser>();
        services.AddScoped<ISecurityEventLogger, SecurityEventLogger>();

        // Hardware: simulator today; swap these three registrations for physical drivers in phase 2.
        services.AddSingleton<SimulatedPlant>();
        services.AddSingleton<IMachineSensorProvider>(sp => sp.GetRequiredService<SimulatedPlant>());
        services.AddSingleton<IWeighingScaleProvider>(sp => sp.GetRequiredService<SimulatedPlant>());
        services.AddSingleton<ISimulatorControl>(sp => sp.GetRequiredService<SimulatedPlant>());
        if (config.GetValue("Simulator:Enabled", true))
        {
            services.AddHostedService<TelemetryWorker>();
            services.AddHostedService<ScaleWorker>();
        }

        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        services.AddSingleton<IShiftReportExporter, PdfShiftReportExporter>();
        services.AddSingleton<IShiftReportExporter, CsvShiftReportExporter>();

        return services;
    }

    /// <summary>Applies migrations (PostgreSQL) or creates the schema (SQLite demo), then seeds master data.</summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, IConfiguration config, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LineGuardDbContext>();
        if (db.Database.IsSqlite()) await db.Database.EnsureCreatedAsync(ct);
        else if (config.GetValue("Database:ApplyMigrationsOnStartup", false)) await db.Database.MigrateAsync(ct);

        // Create/load the Data Protection key ring now, outside any data transaction (with the DB key store a key
        // created lazily inside a SaveChanges would contend for the same database).
        scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(LineGuardDbContext.FormulationProtectorPurpose).Protect("warm-up");
        await scope.ServiceProvider.GetRequiredService<DbSeeder>().SeedAsync(ct);
    }
}
