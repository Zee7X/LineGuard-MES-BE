using FluentValidation;
using LineGuard.Application.Alerts;
using LineGuard.Application.Audit;
using LineGuard.Application.Auth;
using LineGuard.Application.Batches;
using LineGuard.Application.Downtime;
using LineGuard.Application.Hardware;
using LineGuard.Application.Machines;
using LineGuard.Application.Monitoring;
using LineGuard.Application.Oee;
using LineGuard.Application.Qc;
using LineGuard.Application.Reports;
using LineGuard.Application.Security;
using LineGuard.Application.Users;
using Microsoft.Extensions.DependencyInjection;

namespace LineGuard.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<PlantRuntimeState>();
        services.AddSingleton<PlantActivityTracker>();
        services.AddSingleton<SignatureTokenStore>();

        services.AddScoped<AuthService>();
        services.AddScoped<ISignatureService, SignatureService>();
        services.AddScoped<UserService>();
        services.AddScoped<MachineService>();
        services.AddScoped<PlantMonitorService>();
        services.AddScoped<BatchService>();
        services.AddScoped<QcService>();
        services.AddScoped<DowntimeService>();
        services.AddScoped<AlertService>();
        services.AddScoped<OeeService>();
        services.AddScoped<ShiftReportService>();
        services.AddScoped<AuditService>();
        services.AddScoped<SimulatorService>();

        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly, includeInternalTypes: true);
        return services;
    }
}
