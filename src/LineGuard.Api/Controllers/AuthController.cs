using LineGuard.Api.Security;
using LineGuard.Application.Auth;
using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LineGuard.Api.Controllers;

[ApiController]
[Route("api/v1/auth")]
[Produces("application/json")]
public sealed class AuthController(AuthService auth, ISignatureService signatures, ICurrentUser currentUser) : ControllerBase
{
    /// <summary>FR-1.1/1.2: login with EmployeeId + password and bind the active shift.</summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    public Task<AuthResponse> Login(LoginRequest request, CancellationToken ct) => auth.LoginAsync(request, ct);

    /// <summary>Rotates the refresh token. Re-use of a rotated token revokes the whole session family.</summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.AuthAnonymous)]
    public Task<AuthResponse> Refresh(RefreshRequest request, CancellationToken ct) => auth.RefreshAsync(request, ct);

    [HttpPost("logout")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.AuthAnonymous)]
    public async Task<IActionResult> Logout(LogoutRequest request, CancellationToken ct)
    {
        await auth.LogoutAsync(request, ct);
        return NoContent();
    }

    /// <summary>
    /// Electronic signature: re-enter password to obtain a single-use token for one critical action.
    /// Pass employeeId to co-sign on someone else's station (e.g. supervisor override at an operator HMI).
    /// </summary>
    [HttpPost("verify-signature")]
    [Authorize(Policy = Policies.ViewDashboard)]
    [EnableRateLimiting(RateLimitPolicies.Api)]
    public async Task<SignatureResponse> VerifySignature(VerifySignatureRequest request, CancellationToken ct)
    {
        var (token, expires, signer) = await signatures.SignAsync(request.EmployeeId, request.Password, request.Purpose, ct);
        return new SignatureResponse(token, expires, signer.UserId, signer.FullName, signer.Role);
    }

    [HttpGet("me")]
    [Authorize(Policy = Policies.ViewDashboard)]
    [EnableRateLimiting(RateLimitPolicies.Api)]
    public SessionUserDto Me() => new(
        currentUser.RequireUserId(), currentUser.EmployeeId!, User.FindFirst("name")?.Value ?? string.Empty,
        currentUser.Role!.Value, currentUser.Shift);
}
