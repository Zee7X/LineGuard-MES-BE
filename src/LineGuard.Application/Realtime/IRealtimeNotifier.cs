using LineGuard.Application.Contracts;

namespace LineGuard.Application.Realtime;

/// <summary>Pushes events to connected clients (SignalR hub /hubs/plant).</summary>
public interface IRealtimeNotifier
{
    Task TelemetryAsync(TelemetryDto data, CancellationToken ct = default);
    Task ScaleReadingAsync(ScaleReadingDto data, CancellationToken ct = default);
    Task AlertAsync(AlertEventDto alert, CancellationToken ct = default);
    Task BatchStatusUpdatedAsync(BatchSummaryDto batch, CancellationToken ct = default);
    Task MachineStatusChangedAsync(MachineDto machine, CancellationToken ct = default);
    Task DowntimeUpdatedAsync(DowntimeDto downtime, CancellationToken ct = default);
}

public static class RealtimeGroups
{
    public const string AllLines = "ALL";
    public static string Line(string lineArea) => $"line:{lineArea.ToUpperInvariant()}";
}
