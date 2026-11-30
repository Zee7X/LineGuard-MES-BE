using LineGuard.Api.Security;
using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Monitoring;
using LineGuard.Application.Realtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Api.Hubs;

public interface IPlantClient
{
    Task ReceiveTelemetry(TelemetryDto data);
    Task ReceiveScaleReading(ScaleReadingDto data);
    Task ReceiveAlert(AlertEventDto alert);
    Task BatchStatusUpdated(BatchSummaryDto batch);
    Task MachineStatusChanged(MachineDto machine);
    Task DowntimeUpdated(DowntimeDto downtime);
}

/// <summary>
/// /hubs/plant. JWT is validated during the handshake; the connection closes when the token expires.
/// Telemetry and scale readings are sent per line group; subscribe to "ALL" for the plant overview or to a single
/// line (e.g. "L01") to save bandwidth. Alerts, batch, machine and downtime events go to every connection.
/// </summary>
[Authorize(Policy = Policies.ViewDashboard)]
public sealed class PlantHub(IAppDbContext db, PlantActivityTracker activity, ILogger<PlantHub> logger) : Hub<IPlantClient>
{
    public override Task OnConnectedAsync()
    {
        activity.Connected();
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        activity.Disconnected();
        return base.OnDisconnectedAsync(exception);
    }

    public async Task SubscribeLineGroup(string lineArea)
    {
        var group = await ResolveGroupAsync(lineArea);
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
        logger.LogDebug("Connection {ConnectionId} subscribed to {Group}", Context.ConnectionId, group);
    }

    public async Task UnsubscribeLineGroup(string lineArea)
    {
        var group = await ResolveGroupAsync(lineArea);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
    }

    private async Task<string> ResolveGroupAsync(string lineArea)
    {
        var normalized = (lineArea ?? string.Empty).Trim().ToUpperInvariant();
        if (normalized == RealtimeGroups.AllLines) return RealtimeGroups.AllLines;
        if (normalized.Length is 0 or > 16 || !await db.Machines.AnyAsync(m => m.LineArea == normalized))
        {
            throw new HubException("Unknown line area.");
        }
        return RealtimeGroups.Line(normalized);
    }
}

public sealed class SignalRRealtimeNotifier(IHubContext<PlantHub, IPlantClient> hub) : IRealtimeNotifier
{
    public Task TelemetryAsync(TelemetryDto data, CancellationToken ct = default) =>
        hub.Clients.Groups(RealtimeGroups.Line(data.LineArea), RealtimeGroups.AllLines).ReceiveTelemetry(data);

    public Task ScaleReadingAsync(ScaleReadingDto data, CancellationToken ct = default) =>
        hub.Clients.Groups(RealtimeGroups.Line(data.LineArea), RealtimeGroups.AllLines).ReceiveScaleReading(data);

    public Task AlertAsync(AlertEventDto alert, CancellationToken ct = default) => hub.Clients.All.ReceiveAlert(alert);

    public Task BatchStatusUpdatedAsync(BatchSummaryDto batch, CancellationToken ct = default) => hub.Clients.All.BatchStatusUpdated(batch);

    public Task MachineStatusChangedAsync(MachineDto machine, CancellationToken ct = default) => hub.Clients.All.MachineStatusChanged(machine);

    public Task DowntimeUpdatedAsync(DowntimeDto downtime, CancellationToken ct = default) => hub.Clients.All.DowntimeUpdated(downtime);
}
