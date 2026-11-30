using System.Net;
using System.Text.RegularExpressions;
using LineGuard.Application.Contracts;
using LineGuard.Application.Hardware;
using LineGuard.Application.Machines;
using LineGuard.Application.Monitoring;
using LineGuard.Domain;
using LineGuard.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LineGuard.Tests;

public sealed class OperationsTests(LineGuardFactory factory) : IClassFixture<LineGuardFactory>
{
    private async Task<MachineOverviewDto> MachineAsync(HttpClient client, string code) =>
        (await (await client.GetAsync("/api/v1/machines")).ReadAsync<List<MachineOverviewDto>>()).Single(m => m.Machine.Code == code);

    private async Task<BatchSummaryDto> CreateBatchAsync(HttpClient spv, Guid machineId, decimal target = 500m, decimal tol = 2m) =>
        await (await spv.PostJsonAsync("/api/v1/batches", new CreateBatchRequest(machineId, "PP-H350", target, tol))).ReadAsync<BatchSummaryDto>();

    private static async Task PlaceAndSettleAsync(HttpClient client, Guid machineId, decimal weight)
    {
        (await client.PostJsonAsync("/api/v1/simulator/scale/place-load", new PlaceLoadRequest(machineId, weight, null))).EnsureSuccessStatusCode();
        await Task.Delay(400);
    }

    [Fact]
    public async Task Weighing_flow_assigns_lot_id_deducts_wip_and_queues_qc()
    {
        var spv = await factory.ClientForAsync("spv001");
        var opr = await factory.ClientForAsync("opr001");
        var machine = await MachineAsync(opr, "MX-01");
        var batch = await CreateBatchAsync(spv, machine.Machine.Id);
        Assert.Equal(BatchStatus.PENDING_WEIGHING, batch.Status);
        Assert.Matches(new Regex(@"^PO-\d{8}-\d{4}$"), batch.OrderNumber);

        var wipBefore = (await (await opr.GetAsync("/api/v1/products")).ReadAsync<List<ProductDto>>()).Single(p => p.Code == "PP-H350").WipStockKg;

        // Scale not stable yet -> 409.
        (await opr.PostJsonAsync("/api/v1/simulator/scale/place-load", new PlaceLoadRequest(machine.Machine.Id, 503m, null))).EnsureSuccessStatusCode();
        var early = await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight", new CaptureWeightRequest(null, null));
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Equal("SCALE_NOT_STABLE", await early.ErrorCodeAsync());

        await Task.Delay(400);
        var captured = await (await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight", new CaptureWeightRequest(null, null))).ReadAsync<BatchSummaryDto>();
        Assert.Equal(BatchStatus.PENDING_QC, captured.Status);
        Assert.Equal(503m, captured.ActualWeightKg);
        Assert.Equal(0.6m, captured.VariancePct);
        Assert.Matches(new Regex(@"^LOT-\d{8}-L01-\d{4}$"), captured.BatchCode!);

        var wipAfter = (await (await opr.GetAsync("/api/v1/products")).ReadAsync<List<ProductDto>>()).Single(p => p.Code == "PP-H350").WipStockKg;
        Assert.Equal(wipBefore - 503m, wipAfter);

        var qc = await factory.ClientForAsync("qc001", null);
        var pending = await (await qc.GetAsync("/api/v1/qc/pending")).ReadAsync<List<QcPendingDto>>();
        Assert.Contains(pending, p => p.Batch.Id == batch.Id && p.Inspection.Decision == QcDecision.PENDING);

        // Locked after capture.
        var again = await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight", new CaptureWeightRequest(null, null));
        Assert.Equal("BATCH_ALREADY_WEIGHED", await again.ErrorCodeAsync());
    }

    [Fact]
    public async Task Out_of_tolerance_requires_a_supervisor_signature()
    {
        var spv = await factory.ClientForAsync("spv001");
        var opr = await factory.ClientForAsync("opr002");
        var machine = await MachineAsync(opr, "MX-03");
        var batch = await CreateBatchAsync(spv, machine.Machine.Id, 200m, 2m);
        await PlaceAndSettleAsync(opr, machine.Machine.Id, 210m); // +5 %

        var blocked = await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight", new CaptureWeightRequest(null, null));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        Assert.Equal("OUT_OF_TOLERANCE", await blocked.ErrorCodeAsync());

        // An operator cannot sign the override.
        var operatorSignature = await opr.SignAsync(LineGuardFactory.Password, "WEIGHT_OVERRIDE");
        var wrongSigner = await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight",
            new CaptureWeightRequest(new WeightOverrideRequest(operatorSignature, "Operator trying to override"), null));
        Assert.Equal(HttpStatusCode.Forbidden, wrongSigner.StatusCode);

        // Supervisor co-signs at the operator's station.
        var supervisorSignature = await opr.SignAsync(LineGuardFactory.Password, "WEIGHT_OVERRIDE", employeeId: "SPV001");
        var ok = await (await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight",
            new CaptureWeightRequest(new WeightOverrideRequest(supervisorSignature, "Material density variation approved"), null))).ReadAsync<BatchSummaryDto>();
        Assert.Equal(WeighingResult.OUT_OF_TOLERANCE_OVERRIDDEN, ok.WeighingResult);
        Assert.Equal(5m, ok.VariancePct);

        // Signature tokens are single-use.
        var batch2 = await CreateBatchAsync(spv, machine.Machine.Id, 200m, 2m);
        var replay = await opr.PostJsonAsync($"/api/v1/batches/{batch2.Id}/capture-weight",
            new CaptureWeightRequest(new WeightOverrideRequest(supervisorSignature, "Replay of an old signature"), null));
        Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
        Assert.Equal("SIGNATURE_INVALID", await replay.ErrorCodeAsync());
    }

    [Fact]
    public async Task Qc_decision_needs_esign_is_final_and_respects_segregation_of_duties()
    {
        var spv = await factory.ClientForAsync("spv001");
        var opr = await factory.ClientForAsync("opr001");
        var qc = await factory.ClientForAsync("qc001", null);
        var machine = await MachineAsync(opr, "MX-02");

        var batch = await CreateBatchAsync(spv, machine.Machine.Id, 100m, 2m);
        await PlaceAndSettleAsync(opr, machine.Machine.Id, 100.5m);
        (await opr.PostJsonAsync($"/api/v1/batches/{batch.Id}/capture-weight", new CaptureWeightRequest(null, null))).EnsureSuccessStatusCode();

        var unsigned = await qc.PostJsonAsync($"/api/v1/qc/{batch.Id}/inspect",
            new QcInspectRequest(7.0, 0.2, 1500, true, QcDecision.PASS, null, "not-a-real-token", null));
        Assert.Equal(HttpStatusCode.Forbidden, unsigned.StatusCode);

        var sig = await qc.SignAsync(LineGuardFactory.Password, "QC_DECISION");
        var passed = await (await qc.PostJsonAsync($"/api/v1/qc/{batch.Id}/inspect",
            new QcInspectRequest(7.0, 0.2, 1500, true, QcDecision.PASS, "All parameters within spec", sig, null))).ReadAsync<QcPendingDto>();
        Assert.Equal(BatchStatus.PASS, passed.Batch.Status);

        var sig2 = await qc.SignAsync(LineGuardFactory.Password, "QC_DECISION");
        var change = await qc.PostJsonAsync($"/api/v1/qc/{batch.Id}/inspect",
            new QcInspectRequest(7.0, 0.2, 1500, true, QcDecision.REJECT, "Trying to change", sig2, null));
        Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
        Assert.Equal("QC_LOCKED", await change.ErrorCodeAsync());

        // SoD: an operator who weighed a batch and later becomes a QC inspector still cannot release it.
        var admin = await factory.ClientForAsync("adm001", null);
        var weighed = await CreateBatchAsync(spv, machine.Machine.Id, 100m, 2m);
        var opr2 = await factory.ClientForAsync("opr002");
        await PlaceAndSettleAsync(opr2, machine.Machine.Id, 100m);
        (await opr2.PostJsonAsync($"/api/v1/batches/{weighed.Id}/capture-weight", new CaptureWeightRequest(null, null))).EnsureSuccessStatusCode();

        var users = await (await admin.GetAsync("/api/v1/users")).ReadAsync<List<UserDto>>();
        var opr2User = users.Single(u => u.EmployeeId == "OPR002");
        (await admin.PutAsync($"/api/v1/users/{opr2User.Id}", System.Net.Http.Json.JsonContent.Create(
            new UpdateUserRequest(opr2User.FullName, UserRole.QcInspector, true), options: Api.Json))).EnsureSuccessStatusCode();

        var formerOperator = await factory.ClientForAsync("opr002", null);
        var sod = await formerOperator.PostJsonAsync($"/api/v1/qc/{weighed.Id}/inspect",
            new QcInspectRequest(7.0, 0.2, 1500, true, QcDecision.PASS, null, await formerOperator.SignAsync(LineGuardFactory.Password, "QC_DECISION"), null));
        Assert.Equal(HttpStatusCode.Forbidden, sod.StatusCode);
        Assert.Equal("SEGREGATION_OF_DUTIES", await sod.ErrorCodeAsync());

        (await admin.PutAsync($"/api/v1/users/{opr2User.Id}", System.Net.Http.Json.JsonContent.Create(
            new UpdateUserRequest(opr2User.FullName, UserRole.Operator, true), options: Api.Json))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Fault_opens_downtime_which_needs_root_cause_before_running_again()
    {
        var opr = await factory.ClientForAsync("opr001");
        var spv = await factory.ClientForAsync("spv001");
        var machine = await MachineAsync(opr, "MX-04");

        await TickAsync();
        (await spv.PostJsonAsync("/api/v1/simulator/inject-anomaly", new InjectAnomalyRequest(machine.Machine.Id, AnomalyScenario.EMERGENCY_STOP))).EnsureSuccessStatusCode();
        await TickAsync();

        Assert.Equal(MachineState.STOPPED, (await MachineAsync(opr, "MX-04")).Machine.Status);
        var open = (await (await opr.GetAsync($"/api/v1/downtimes?open=true&machineId={machine.Machine.Id}")).ReadAsync<List<DowntimeDto>>()).Single();

        // Still stopped on following ticks: the fault is latched.
        await TickAsync();
        Assert.Equal(MachineState.STOPPED, (await MachineAsync(opr, "MX-04")).Machine.Status);

        var invalid = await opr.PostJsonAsync($"/api/v1/downtimes/{open.Id}/resolve", new { reasonCategory = "MECHANICAL", notes = "" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var resolved = await (await opr.PostJsonAsync($"/api/v1/downtimes/{open.Id}/resolve",
            new ResolveDowntimeRequest(DowntimeReason.MECHANICAL, "Emergency stop pressed, guard re-closed"))).ReadAsync<DowntimeDto>();
        Assert.NotNull(resolved.EndedAtUtc);

        await TickAsync();
        Assert.Equal(MachineState.RUNNING, (await MachineAsync(opr, "MX-04")).Machine.Status);

        var oee = await (await opr.GetAsync($"/api/v1/machines/{machine.Machine.Id}/oee")).ReadAsync<OeeDto>();
        Assert.InRange(oee.Availability, 0, 1);
    }

    [Fact]
    public async Task Threshold_excursion_raises_one_alert_that_must_be_acknowledged()
    {
        var opr = await factory.ClientForAsync("opr001");
        var spv = await factory.ClientForAsync("spv001");
        var machine = await MachineAsync(opr, "MX-01");

        (await spv.PostJsonAsync("/api/v1/simulator/inject-anomaly", new InjectAnomalyRequest(machine.Machine.Id, AnomalyScenario.OVERHEAT))).EnsureSuccessStatusCode();
        for (var i = 0; i < 40; i++) await TickAsync();

        var alerts = await (await opr.GetAsync($"/api/v1/alerts?unacknowledged=true&machineId={machine.Machine.Id}")).ReadAsync<List<AlertEventDto>>();
        var temperature = alerts.Where(a => a.MetricName == PlantMonitorService.MetricTemperature).ToList();
        Assert.InRange(temperature.Count, 1, 2); // one WARNING, possibly escalated once to CRITICAL — never one per tick

        var ack = await (await opr.PostJsonAsync($"/api/v1/alerts/{temperature[0].Id}/acknowledge",
            new AcknowledgeAlertRequest("Reduced heater setpoint"))).ReadAsync<AlertEventDto>();
        Assert.NotNull(ack.AcknowledgedAtUtc);

        (await spv.PostJsonAsync("/api/v1/simulator/inject-anomaly", new InjectAnomalyRequest(machine.Machine.Id, AnomalyScenario.CLEAR))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Shift_report_exports_pdf_and_csv()
    {
        var spv = await factory.ClientForAsync("spv001");
        var pdf = await spv.GetAsync("/api/v1/reports/shift/export?format=pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));

        var csv = await spv.GetAsync("/api/v1/reports/shift/export?format=csv");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        Assert.Contains("TotalBatches", await csv.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await spv.GetAsync("/api/v1/reports/shift/export?format=xlsx")).StatusCode);
    }

    private async Task TickAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PlantMonitorService>().TickAsync(CancellationToken.None);
    }
}

public sealed class AuditTrailTests(LineGuardFactory factory) : IClassFixture<LineGuardFactory>
{
    [Fact]
    public async Task Changes_are_audited_and_hash_chain_detects_tampering()
    {
        var admin = await factory.ClientForAsync("adm001", null);
        var created = await (await admin.PostJsonAsync("/api/v1/users",
            new CreateUserRequest("AUD01", "Audit Subject", "AuditPass12345", UserRole.Operator))).ReadAsync<UserDto>();
        (await admin.PutAsync($"/api/v1/users/{created.Id}", System.Net.Http.Json.JsonContent.Create(
            new UpdateUserRequest("Audit Subject Renamed", UserRole.Operator, true), options: Api.Json))).EnsureSuccessStatusCode();

        var logs = await (await admin.GetAsync($"/api/v1/audit-logs?entityName=User&entityId={created.Id}")).ReadAsync<PagedResult<AuditLogDto>>();
        Assert.Contains(logs.Items, l => l.Action == AuditAction.INSERT && l.UserRole == "Admin");
        var update = logs.Items.Single(l => l.Action == AuditAction.UPDATE);
        Assert.Contains("Audit Subject Renamed", update.NewValuesJson, StringComparison.Ordinal);
        Assert.Contains("\"FullName\":\"Audit Subject\"", update.OldValuesJson, StringComparison.Ordinal);
        Assert.All(logs.Items, l => Assert.DoesNotContain("argon2id", (l.NewValuesJson ?? "") + (l.OldValuesJson ?? ""), StringComparison.Ordinal));

        var valid = await (await admin.GetAsync("/api/v1/audit-logs/verify")).ReadAsync<AuditChainVerificationDto>();
        Assert.True(valid.IsValid, valid.Reason);

        // EF guard: audit rows cannot be modified through the application.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LineGuardDbContext>();
            var row = await db.AuditLogs.FirstAsync();
            row.NewValuesJson = "{}";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        // Direct database tampering (bypassing the app) breaks the chain.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LineGuardDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE AuditLogs SET NewValuesJson = '{{\"FullName\":\"Forged\"}}' WHERE Id = {update.Id}");
        }

        var broken = await (await admin.GetAsync("/api/v1/audit-logs/verify")).ReadAsync<AuditChainVerificationDto>();
        Assert.False(broken.IsValid);
        Assert.Equal(update.Id, broken.FirstBrokenId);
    }

    [Fact]
    public async Task Supervisor_only_sees_shop_floor_entities()
    {
        var spv = await factory.ClientForAsync("spv001");
        var page = await (await spv.GetAsync("/api/v1/audit-logs?pageSize=200")).ReadAsync<PagedResult<AuditLogDto>>();
        Assert.DoesNotContain(page.Items, l => l.EntityName == nameof(User));
    }

    [Fact]
    public async Task Hard_delete_of_operational_data_is_blocked()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LineGuardDbContext>();
        var machine = await db.Machines.FirstAsync();
        db.Machines.Remove(machine);
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Formulation_notes_are_encrypted_at_rest()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LineGuardDbContext>();
        var raw = await db.Database.SqlQuery<string>($"SELECT FormulationNotes AS Value FROM Products WHERE Code = 'PP-H350'").SingleAsync();
        Assert.DoesNotContain("catalyst", raw, StringComparison.OrdinalIgnoreCase);
        var decrypted = await db.Products.Where(p => p.Code == "PP-H350").Select(p => p.FormulationNotes).SingleAsync();
        Assert.Contains("catalyst", decrypted, StringComparison.OrdinalIgnoreCase);
    }
}
