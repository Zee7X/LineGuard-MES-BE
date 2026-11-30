using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LineGuard.Application.Auth;

public sealed class AuthService(
    IAppDbContext db,
    IPasswordHasher hasher,
    ITokenService tokens,
    ICurrentUser currentUser,
    ISecurityEventLogger securityLog,
    ISessionRevocationList revocations,
    IOptions<SecurityOptions> securityOptions,
    IOptions<JwtOptions> jwtOptions,
    TimeProvider clock)
{
    private const string InvalidCredentialsMessage = "Invalid employee ID or password.";
    private const string RevokedRotated = "ROTATED";

    // Pre-computed hash so that unknown accounts cost the same time as known ones (no user enumeration).
    private static string? _dummyHash;

    public static string NormalizeEmployeeId(string employeeId) => employeeId.Trim().ToUpperInvariant();

    public async Task<AuthResponse> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        var employeeId = NormalizeEmployeeId(request.EmployeeId);
        var user = await VerifyCredentialsAsync(employeeId, request.Password, "LOGIN", ct);

        if (user.Role is UserRole.Operator or UserRole.Supervisor && request.Shift is null)
        {
            throw new BusinessRuleException("SHIFT_REQUIRED", "Operators and supervisors must select an active shift.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var familyId = Guid.NewGuid();
        var refresh = tokens.CreateOpaqueToken();
        var refreshRow = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = tokens.Hash(refresh),
            FamilyId = familyId,
            ShiftCode = request.Shift,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddHours(jwtOptions.Value.RefreshTokenHours),
            CreatedByIp = currentUser.IpAddress,
            DeviceId = request.DeviceId ?? currentUser.DeviceId,
        };
        db.RefreshTokens.Add(refreshRow);
        await db.SaveChangesAsync(ct);

        securityLog.Log("LOGIN_SUCCESS", $"User logged in (shift {request.Shift?.ToString() ?? "-"}).", user.Id, user.EmployeeId);
        var (access, accessExp) = tokens.CreateAccessToken(user, request.Shift, familyId);
        return new AuthResponse(access, accessExp, refresh, refreshRow.ExpiresAtUtc,
            new SessionUserDto(user.Id, user.EmployeeId, user.FullName, user.Role, request.Shift));
    }

    public async Task<AuthResponse> RefreshAsync(RefreshRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var hash = tokens.Hash(request.RefreshToken);
        var existing = await db.RefreshTokens.Include(t => t.User).SingleOrDefaultAsync(t => t.TokenHash == hash, ct);

        if (existing?.User is null)
        {
            securityLog.Log("REFRESH_UNKNOWN_TOKEN", "Refresh attempted with an unknown token.");
            throw new AuthenticationFailedException("INVALID_REFRESH_TOKEN", "Session is invalid. Please log in again.");
        }

        if (existing.RevokedAtUtc is not null)
        {
            if (existing.RevokedReason == RevokedRotated)
            {
                // A rotated token was presented again: it was stolen or replayed. Kill the whole session family.
                var revoked = await RevokeFamilyAsync(existing.FamilyId, "REUSE_DETECTED", now, ct);
                securityLog.Log("REFRESH_TOKEN_REUSE",
                    $"Rotated refresh token reused; revoked {revoked} token(s) in family {existing.FamilyId}.",
                    existing.UserId, existing.User.EmployeeId, critical: true);
            }
            throw new AuthenticationFailedException("INVALID_REFRESH_TOKEN", "Session is invalid. Please log in again.");
        }

        if (existing.ExpiresAtUtc <= now)
        {
            throw new AuthenticationFailedException("REFRESH_TOKEN_EXPIRED", "Session expired. Please log in again.");
        }

        var user = existing.User;
        if (!user.IsActive || (user.LockoutEndUtc is { } lockEnd && lockEnd > now))
        {
            await RevokeFamilyAsync(existing.FamilyId, "ACCOUNT_DISABLED", now, ct);
            securityLog.Log("REFRESH_DENIED", "Refresh denied for inactive or locked account.", user.Id, user.EmployeeId);
            throw new AuthenticationFailedException("INVALID_REFRESH_TOKEN", "Session is invalid. Please log in again.");
        }

        var newRaw = tokens.CreateOpaqueToken();
        var newHash = tokens.Hash(newRaw);

        // Conditional update guards against two concurrent refreshes of the same token.
        var rotated = await db.RefreshTokens
            .Where(t => t.Id == existing.Id && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RevokedAtUtc, now)
                .SetProperty(t => t.RevokedReason, RevokedRotated)
                .SetProperty(t => t.ReplacedByTokenHash, newHash), ct);
        if (rotated != 1)
        {
            throw new AuthenticationFailedException("INVALID_REFRESH_TOKEN", "Session is invalid. Please log in again.");
        }

        var replacement = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = newHash,
            FamilyId = existing.FamilyId,
            ShiftCode = existing.ShiftCode,
            CreatedAtUtc = now,
            // Absolute session lifetime: rotation never extends past the original shift-length expiry.
            ExpiresAtUtc = existing.ExpiresAtUtc,
            CreatedByIp = currentUser.IpAddress,
            DeviceId = request.DeviceId ?? existing.DeviceId,
        };
        db.RefreshTokens.Add(replacement);
        await db.SaveChangesAsync(ct);

        var (access, accessExp) = tokens.CreateAccessToken(user, existing.ShiftCode, existing.FamilyId);
        return new AuthResponse(access, accessExp, newRaw, replacement.ExpiresAtUtc,
            new SessionUserDto(user.Id, user.EmployeeId, user.FullName, user.Role, existing.ShiftCode));
    }

    public async Task LogoutAsync(LogoutRequest request, CancellationToken ct)
    {
        var hash = tokens.Hash(request.RefreshToken);
        var existing = await db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (existing is null) return; // idempotent, no information leak

        var now = clock.GetUtcNow().UtcDateTime;
        await RevokeFamilyAsync(existing.FamilyId, "LOGOUT", now, ct);
        securityLog.Log("LOGOUT", "User logged out; session revoked.", existing.UserId);
    }

    public async Task<int> RevokeAllForUserAsync(Guid userId, string reason, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var families = await db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAtUtc == null)
            .Select(t => t.FamilyId).Distinct().ToListAsync(ct);
        foreach (var family in families) revocations.Revoke(family);
        return await db.RefreshTokens
            .Where(t => t.UserId == userId && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAtUtc, now).SetProperty(t => t.RevokedReason, reason), ct);
    }

    /// <summary>
    /// Shared credential check for login and e-signatures: lockout, failed-attempt counting and timing-safe misses.
    /// </summary>
    public async Task<User> VerifyCredentialsAsync(string employeeId, string password, string context, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var options = securityOptions.Value;
        var user = await db.Users.SingleOrDefaultAsync(u => u.EmployeeId == employeeId, ct);

        if (user is null)
        {
            _dummyHash ??= hasher.Hash("lineguard-dummy-password");
            hasher.Verify(password, _dummyHash);
            securityLog.Log($"{context}_FAILED", "Unknown employee ID.", employeeId: employeeId);
            throw new AuthenticationFailedException("INVALID_CREDENTIALS", InvalidCredentialsMessage);
        }

        if (user.LockoutEndUtc is { } lockoutEnd && lockoutEnd > now)
        {
            securityLog.Log($"{context}_LOCKED", "Attempt on a locked account.", user.Id, user.EmployeeId);
            var ex = new AuthenticationFailedException("ACCOUNT_LOCKED", "Account is temporarily locked. Try again later.");
            ex.Extensions["lockoutEndUtc"] = lockoutEnd;
            throw ex;
        }

        if (!hasher.Verify(password, user.PasswordHash) || !user.IsActive)
        {
            if (user.IsActive)
            {
                user.FailedLoginCount++;
                if (user.FailedLoginCount >= options.MaxFailedLoginAttempts)
                {
                    user.LockoutEndUtc = now.AddMinutes(options.LockoutMinutes);
                    user.FailedLoginCount = 0;
                    securityLog.Log("ACCOUNT_LOCKOUT",
                        $"Account locked for {options.LockoutMinutes} minutes after {options.MaxFailedLoginAttempts} failed attempts.",
                        user.Id, user.EmployeeId, critical: true);
                }
                await db.SaveChangesAsync(ct);
            }

            securityLog.Log($"{context}_FAILED", user.IsActive ? "Wrong password." : "Inactive account.", user.Id, user.EmployeeId);
            throw new AuthenticationFailedException("INVALID_CREDENTIALS", InvalidCredentialsMessage);
        }

        if (user.FailedLoginCount != 0 || user.LockoutEndUtc is not null)
        {
            user.FailedLoginCount = 0;
            user.LockoutEndUtc = null;
            await db.SaveChangesAsync(ct);
        }

        return user;
    }

    private Task<int> RevokeFamilyAsync(Guid familyId, string reason, DateTime now, CancellationToken ct)
    {
        // Access tokens of this session stop working immediately, not only after they expire.
        revocations.Revoke(familyId);
        return db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAtUtc, now).SetProperty(t => t.RevokedReason, reason), ct);
    }
}
