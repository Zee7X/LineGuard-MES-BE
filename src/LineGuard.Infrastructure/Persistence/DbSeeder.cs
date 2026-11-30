using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace LineGuard.Infrastructure.Persistence;

/// <summary>
/// Seeds master data (machines, products). Demo users are only created when Seed:DemoPassword is supplied through
/// user-secrets or an environment variable; no credential is ever stored in the repository.
/// </summary>
public sealed class DbSeeder(LineGuardDbContext db, IPasswordHasher hasher, IConfiguration config, ILogger<DbSeeder> logger)
{
    public async Task SeedAsync(CancellationToken ct = default)
    {
        if (!await db.Machines.AnyAsync(ct))
        {
            db.Machines.AddRange(
                new Machine { Code = "MX-01", Name = "Polymer Reactor R-101", LineArea = "L01", NominalTempC = 180, MaxTempC = 200, NominalPressureBar = 6, MaxPressureBar = 8, NominalSpeed = 45, IdealCycleTimeSec = 1800 },
                new Machine { Code = "MX-02", Name = "Extruder EX-102", LineArea = "L01", NominalTempC = 220, MaxTempC = 240, NominalPressureBar = 12, MaxPressureBar = 15, NominalSpeed = 60, IdealCycleTimeSec = 1200 },
                new Machine { Code = "MX-03", Name = "Pasteurizer PS-201", LineArea = "L02", NominalTempC = 72, MaxTempC = 80, NominalPressureBar = 3, MaxPressureBar = 4, NominalSpeed = 30, IdealCycleTimeSec = 900 },
                new Machine { Code = "MX-04", Name = "Filling Line FL-202", LineArea = "L02", NominalTempC = 25, MaxTempC = 35, NominalPressureBar = 2, MaxPressureBar = 3, NominalSpeed = 120, IdealCycleTimeSec = 600 });
            logger.LogInformation("Seeded demo machines");
        }

        if (!await db.Products.AnyAsync(ct))
        {
            db.Products.AddRange(
                new Product { Code = "PP-H350", Name = "Polypropylene Homopolymer H350", WipStockKg = 50_000, FormulationNotes = "Ziegler-Natta catalyst; melt flow 3.5 g/10min." },
                new Product { Code = "HDPE-5502", Name = "HDPE Blow Molding 5502", WipStockKg = 40_000, FormulationNotes = "Chromium catalyst; density 0.955 g/cm3." },
                new Product { Code = "JUICE-ORG", Name = "Orange Juice Base 65 Brix", WipStockKg = 20_000, FormulationNotes = "Concentrate ratio 1:5.4; pasteurize 72C/15s." },
                new Product { Code = "SYRUP-GLU", Name = "Glucose Syrup DE42", WipStockKg = 30_000, FormulationNotes = "Acid-enzyme conversion; DE 42." });
            logger.LogInformation("Seeded demo products");
        }

        await db.SaveChangesAsync(ct);

        var demoPassword = config["Seed:DemoPassword"];
        if (await db.Users.AnyAsync(ct)) return;
        if (string.IsNullOrWhiteSpace(demoPassword) || demoPassword.Length < 10)
        {
            logger.LogWarning("No users exist and Seed:DemoPassword is not configured (min 10 chars). Skipping user seeding.");
            return;
        }

        var hash = hasher.Hash(demoPassword);
        db.Users.AddRange(
            new User { EmployeeId = "ADM001", FullName = "System Administrator", Role = UserRole.Admin, PasswordHash = hash },
            new User { EmployeeId = "PM001", FullName = "Plant Manager", Role = UserRole.PlantManager, PasswordHash = hash },
            new User { EmployeeId = "SPV001", FullName = "Shift Supervisor", Role = UserRole.Supervisor, PasswordHash = hash },
            new User { EmployeeId = "OPR001", FullName = "Line Operator L01", Role = UserRole.Operator, PasswordHash = hash },
            new User { EmployeeId = "OPR002", FullName = "Line Operator L02", Role = UserRole.Operator, PasswordHash = hash },
            new User { EmployeeId = "QC001", FullName = "QC Inspector", Role = UserRole.QcInspector, PasswordHash = hash });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded demo users (ADM001, PM001, SPV001, OPR001, OPR002, QC001)");
    }
}
