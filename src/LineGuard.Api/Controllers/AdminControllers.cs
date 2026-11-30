using LineGuard.Api.Security;
using LineGuard.Application.Audit;
using LineGuard.Application.Contracts;
using LineGuard.Application.Reports;
using LineGuard.Application.Users;
using LineGuard.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LineGuard.Api.Controllers;

[Route("api/v1/users")]
[Authorize(Policy = Policies.UserAdmin)]
public sealed class UsersController(UserService users) : ApiControllerBase
{
    [HttpGet]
    public Task<IReadOnlyList<UserDto>> List(CancellationToken ct) => users.ListAsync(ct);

    [HttpGet("{id:guid}")]
    public Task<UserDto> Get(Guid id, CancellationToken ct) => users.GetAsync(id, ct);

    [HttpPost]
    public async Task<ActionResult<UserDto>> Create(CreateUserRequest request, CancellationToken ct)
    {
        var created = await users.CreateAsync(request, ct);
        return CreatedAtAction(nameof(Get), new { id = created.Id }, created);
    }

    [HttpPut("{id:guid}")]
    public Task<UserDto> Update(Guid id, UpdateUserRequest request, CancellationToken ct) => users.UpdateAsync(id, request, ct);

    [HttpPost("{id:guid}/reset-password")]
    public async Task<IActionResult> ResetPassword(Guid id, ResetPasswordRequest request, CancellationToken ct)
    {
        await users.ResetPasswordAsync(id, request, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/unlock")]
    public async Task<IActionResult> Unlock(Guid id, CancellationToken ct)
    {
        await users.UnlockAsync(id, ct);
        return NoContent();
    }
}

[Route("api/v1/reports")]
[Authorize(Policy = Policies.Reports)]
public sealed class ReportsController(ShiftReportService reports) : ApiControllerBase
{
    /// <summary>FR-7.1 shift summary as JSON (defaults to the current shift).</summary>
    [HttpGet("shift")]
    public Task<ShiftReportDto> Shift([FromQuery] ShiftCode? shift, [FromQuery] DateOnly? date, CancellationToken ct) =>
        reports.BuildAsync(date, shift, ct);

    /// <summary>FR-7.2 export: format=pdf|csv.</summary>
    [HttpGet("shift/export")]
    [Produces("application/pdf", "text/csv", "application/problem+json")]
    public async Task<IActionResult> Export([FromQuery] string format, [FromQuery] ShiftCode? shift, [FromQuery] DateOnly? date, CancellationToken ct)
    {
        if (!Enum.TryParse<ReportFormat>(format, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            return Problem(statusCode: 400, title: "format must be 'pdf' or 'csv'.");
        }
        var (content, contentType, fileName) = await reports.ExportAsync(date, shift, parsed, ct);
        return File(content, contentType, fileName);
    }
}

[Route("api/v1/audit-logs")]
public sealed class AuditLogsController(AuditService audit) : ApiControllerBase
{
    /// <summary>FR-7.3: filter the immutable audit trail. Supervisors only see shop-floor entities.</summary>
    [HttpGet]
    [Authorize(Policy = Policies.AuditRead)]
    public Task<PagedResult<AuditLogDto>> Query([FromQuery] AuditQuery query, CancellationToken ct) => audit.QueryAsync(query, ct);

    /// <summary>Recomputes the SHA-256 hash chain and reports the first broken row, if any.</summary>
    [HttpGet("verify")]
    [Authorize(Policy = Policies.AuditVerify)]
    public Task<AuditChainVerificationDto> Verify(CancellationToken ct) => audit.VerifyChainAsync(ct);
}
