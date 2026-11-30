using LineGuard.Api.Security;
using LineGuard.Application.Alerts;
using LineGuard.Application.Batches;
using LineGuard.Application.Contracts;
using LineGuard.Application.Downtime;
using LineGuard.Application.Hardware;
using LineGuard.Application.Machines;
using LineGuard.Application.Oee;
using LineGuard.Application.Qc;
using LineGuard.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LineGuard.Api.Controllers;

[ApiController]
[Produces("application/json")]
[EnableRateLimiting(RateLimitPolicies.Api)]
public abstract class ApiControllerBase : ControllerBase;

[Route("api/v1/machines")]
public sealed class MachinesController(MachineService machines, OeeService oee) : ApiControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<MachineOverviewDto>> List(CancellationToken ct) => machines.ListAsync(ct);

    [HttpGet("{id:guid}")]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<MachineDto> Get(Guid id, CancellationToken ct) => machines.GetAsync(id, ct);

    /// <summary>Telemetry history to initialise the live charts (default 15 minutes, max 240).</summary>
    [HttpGet("{id:guid}/telemetry")]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<TelemetryDto>> Telemetry(Guid id, [FromQuery] int minutes = 15, CancellationToken ct = default) =>
        machines.TelemetryAsync(id, minutes, ct);

    [HttpGet("{id:guid}/scale")]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<ScaleReadingDto> Scale(Guid id, CancellationToken ct) => machines.ScaleAsync(id, ct);

    /// <summary>OEE for a machine and shift (defaults to the current shift).</summary>
    [HttpGet("{id:guid}/oee")]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<OeeDto> Oee(Guid id, [FromQuery] ShiftCode? shift, [FromQuery] DateOnly? date, CancellationToken ct) =>
        oee.CalculateAsync(id, date, shift, ct);

    [HttpGet("oee")]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<OeeDto>> OeeAll([FromQuery] ShiftCode? shift, [FromQuery] DateOnly? date, CancellationToken ct) =>
        oee.CalculateAllAsync(date, shift, ct);

    /// <summary>Admin-only master data change, signed with an electronic signature (MASTER_DATA_CHANGE).</summary>
    [HttpPut("{id:guid}/thresholds")]
    [Authorize(Policy = Policies.MasterData)]
    public Task<MachineDto> UpdateThresholds(Guid id, UpdateThresholdsRequest request, CancellationToken ct) =>
        machines.UpdateThresholdsAsync(id, request, ct);
}

[Route("api/v1/simulator")]
public sealed class SimulatorController(SimulatorService simulator) : ApiControllerBase
{
    /// <summary>FR-2.4: inject OVERHEAT / PRESSURE_SPIKE / EMERGENCY_STOP, or CLEAR the stimulus.</summary>
    [HttpPost("inject-anomaly")]
    [Authorize(Policy = Policies.SimulatorControl)]
    public async Task<IActionResult> InjectAnomaly(InjectAnomalyRequest request, CancellationToken ct)
    {
        await simulator.InjectAnomalyAsync(request, ct);
        return Accepted();
    }

    /// <summary>Simulates placing material on the hopper scale (physical action at the operator station).</summary>
    [HttpPost("scale/place-load")]
    [Authorize(Policy = Policies.ProductionFloor)]
    public Task<ScaleReadingDto> PlaceLoad(PlaceLoadRequest request, CancellationToken ct) => simulator.PlaceLoadAsync(request, ct);

    [HttpPost("scale/{machineId:guid}/clear")]
    [Authorize(Policy = Policies.ProductionFloor)]
    public async Task<IActionResult> ClearLoad(Guid machineId, CancellationToken ct)
    {
        await simulator.ClearLoadAsync(machineId, ct);
        return NoContent();
    }
}

[Route("api/v1/products")]
public sealed class ProductsController(BatchService batches) : ApiControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<ProductDto>> List(CancellationToken ct) => batches.ProductsAsync(ct);
}

[Route("api/v1/batches")]
public sealed class BatchesController(BatchService batches) : ApiControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<BatchSummaryDto>> List([FromQuery] BatchStatus? status, [FromQuery] Guid? machineId,
        [FromQuery] int take = 100, CancellationToken ct = default) => batches.ListAsync(status, machineId, take, ct);

    [HttpGet("{id:guid}")]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<BatchDetailDto> Get(Guid id, CancellationToken ct) => batches.GetAsync(id, ct);

    /// <summary>FR-4.1: supervisor creates a production order.</summary>
    [HttpPost]
    [Authorize(Policy = Policies.CreateOrder)]
    public async Task<ActionResult<BatchSummaryDto>> Create(CreateBatchRequest request, CancellationToken ct)
    {
        var created = await batches.CreateAsync(request, ct);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    /// <summary>FR-4.2..4.4: capture the STABLE scale weight atomically. Out-of-tolerance requires a supervisor signature.</summary>
    [HttpPost("{id:guid}/capture-weight")]
    [Authorize(Policy = Policies.ProductionFloor)]
    public Task<BatchSummaryDto> CaptureWeight(Guid id, CaptureWeightRequest request, CancellationToken ct) =>
        batches.CaptureWeightAsync(id, request, ct);

    /// <summary>Cancels a draft order that was never weighed (soft delete).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Policies.CreateOrder)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
    {
        await batches.CancelAsync(id, ct);
        return NoContent();
    }
}

[Route("api/v1/downtimes")]
public sealed class DowntimesController(DowntimeService downtimes) : ApiControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<DowntimeDto>> List([FromQuery] bool? open, [FromQuery] Guid? machineId,
        [FromQuery] int take = 100, CancellationToken ct = default) => downtimes.ListAsync(open, machineId, take, ct);

    /// <summary>FR-5.2: mandatory root cause; releases the machine back to RUNNING.</summary>
    [HttpPost("{id:guid}/resolve")]
    [Authorize(Policy = Policies.ProductionFloor)]
    public Task<DowntimeDto> Resolve(Guid id, ResolveDowntimeRequest request, CancellationToken ct) =>
        downtimes.ResolveAsync(id, request, ct);
}

[Route("api/v1/alerts")]
public sealed class AlertsController(AlertService alerts) : ApiControllerBase
{
    [HttpGet]
    [Authorize(Policy = Policies.ViewDashboard)]
    public Task<IReadOnlyList<AlertEventDto>> List([FromQuery] bool? unacknowledged, [FromQuery] Guid? machineId,
        [FromQuery] int take = 100, CancellationToken ct = default) => alerts.ListAsync(unacknowledged, machineId, take, ct);

    [HttpPost("{id:guid}/acknowledge")]
    [Authorize(Policy = Policies.ProductionFloor)]
    public Task<AlertEventDto> Acknowledge(Guid id, AcknowledgeAlertRequest request, CancellationToken ct) =>
        alerts.AcknowledgeAsync(id, request, ct);
}

[Route("api/v1/qc")]
public sealed class QcController(QcService qc) : ApiControllerBase
{
    [HttpGet("pending")]
    [Authorize(Policy = Policies.QcQueue)]
    public Task<IReadOnlyList<QcPendingDto>> Pending(CancellationToken ct) => qc.PendingAsync(ct);

    /// <summary>FR-6.2/6.3: submit results and PASS/HOLD/REJECT, signed with QC_DECISION.</summary>
    [HttpPost("{batchId:guid}/inspect")]
    [Authorize(Policy = Policies.QcRelease)]
    public Task<QcPendingDto> Inspect(Guid batchId, QcInspectRequest request, CancellationToken ct) => qc.InspectAsync(batchId, request, ct);
}
