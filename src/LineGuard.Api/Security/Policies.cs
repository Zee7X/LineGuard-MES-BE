using LineGuard.Domain;
using LineGuard.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;

namespace LineGuard.Api.Security;

/// <summary>RBAC matrix from PRD §3.2. Every endpoint and hub method maps to exactly one of these policies.</summary>
public static class Policies
{
    public const string ViewDashboard = nameof(ViewDashboard);
    public const string ProductionFloor = nameof(ProductionFloor);
    public const string CreateOrder = nameof(CreateOrder);
    public const string QcRelease = nameof(QcRelease);
    public const string QcQueue = nameof(QcQueue);
    public const string SimulatorControl = nameof(SimulatorControl);
    public const string MasterData = nameof(MasterData);
    public const string AuditRead = nameof(AuditRead);
    public const string AuditVerify = nameof(AuditVerify);
    public const string UserAdmin = nameof(UserAdmin);
    public const string Reports = nameof(Reports);

    public static readonly IReadOnlyDictionary<string, UserRole[]> Matrix = new Dictionary<string, UserRole[]>
    {
        [ViewDashboard] = Enum.GetValues<UserRole>(),
        // Capture weight, log/resolve downtime, acknowledge alarms, place load on the (simulated) scale.
        [ProductionFloor] = [UserRole.Operator, UserRole.Supervisor],
        [CreateOrder] = [UserRole.Supervisor],
        [QcRelease] = [UserRole.QcInspector],
        [QcQueue] = [UserRole.QcInspector, UserRole.Supervisor],
        [SimulatorControl] = [UserRole.Admin, UserRole.Supervisor],
        [MasterData] = [UserRole.Admin],
        [AuditRead] = [UserRole.Supervisor, UserRole.PlantManager, UserRole.Admin],
        [AuditVerify] = [UserRole.PlantManager, UserRole.Admin],
        [UserAdmin] = [UserRole.Admin],
        [Reports] = [UserRole.Supervisor, UserRole.PlantManager, UserRole.Admin],
    };

    public static void Configure(AuthorizationOptions options)
    {
        foreach (var (name, roles) in Matrix)
        {
            options.AddPolicy(name, p => p
                .RequireAuthenticatedUser()
                .RequireClaim(LineGuardClaims.Role, roles.Select(r => r.ToString())));
        }

        // Anything not explicitly annotated still requires a valid token (deny by default).
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    }
}
