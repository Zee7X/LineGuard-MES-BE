using LineGuard.Application.Auth;
using LineGuard.Application.Common;
using LineGuard.Application.Contracts;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Application.Users;

public sealed class UserService(
    IAppDbContext db,
    IPasswordHasher hasher,
    AuthService auth,
    ICurrentUser currentUser,
    ISecurityEventLogger securityLog,
    TimeProvider clock)
{
    public async Task<IReadOnlyList<UserDto>> ListAsync(CancellationToken ct) =>
        (await db.Users.AsNoTracking().OrderBy(u => u.EmployeeId).ToListAsync(ct)).Select(u => u.ToDto()).ToList();

    public async Task<UserDto> GetAsync(Guid id, CancellationToken ct) =>
        (await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException("User", id)).ToDto();

    public async Task<UserDto> CreateAsync(CreateUserRequest request, CancellationToken ct)
    {
        var employeeId = AuthService.NormalizeEmployeeId(request.EmployeeId);
        if (await db.Users.AnyAsync(u => u.EmployeeId == employeeId, ct))
        {
            throw new ConflictException("EMPLOYEE_ID_TAKEN", "Employee ID is already registered.");
        }

        var user = new User
        {
            EmployeeId = employeeId,
            FullName = request.FullName.Trim(),
            PasswordHash = hasher.Hash(request.Password),
            Role = request.Role,
            CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        securityLog.Log("USER_CREATED", $"User {employeeId} created with role {request.Role}.", currentUser.UserId);
        return user.ToDto();
    }

    public async Task<UserDto> UpdateAsync(Guid id, UpdateUserRequest request, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException("User", id);
        if (user.Id == currentUser.UserId && (!request.IsActive || request.Role != user.Role))
        {
            throw new BusinessRuleException("SELF_MODIFICATION", "Administrators cannot deactivate or change the role of their own account.");
        }

        var roleChanged = user.Role != request.Role;
        var deactivated = user.IsActive && !request.IsActive;
        user.FullName = request.FullName.Trim();
        user.Role = request.Role;
        user.IsActive = request.IsActive;
        await db.SaveChangesAsync(ct);

        if (roleChanged || deactivated)
        {
            // Existing tokens carry the old role claim: force re-login.
            await auth.RevokeAllForUserAsync(user.Id, deactivated ? "ACCOUNT_DISABLED" : "ROLE_CHANGED", ct);
        }
        securityLog.Log("USER_UPDATED", $"User {user.EmployeeId} updated (role {user.Role}, active {user.IsActive}).", currentUser.UserId);
        return user.ToDto();
    }

    public async Task ResetPasswordAsync(Guid id, ResetPasswordRequest request, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException("User", id);
        user.PasswordHash = hasher.Hash(request.NewPassword);
        user.PasswordChangedAtUtc = clock.GetUtcNow().UtcDateTime;
        user.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        await db.SaveChangesAsync(ct);
        await auth.RevokeAllForUserAsync(user.Id, "PASSWORD_RESET", ct);
        securityLog.Log("PASSWORD_RESET", $"Password reset for {user.EmployeeId}.", currentUser.UserId);
    }

    public async Task UnlockAsync(Guid id, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct) ?? throw new NotFoundException("User", id);
        user.FailedLoginCount = 0;
        user.LockoutEndUtc = null;
        await db.SaveChangesAsync(ct);
        securityLog.Log("ACCOUNT_UNLOCKED", $"Account {user.EmployeeId} unlocked by administrator.", currentUser.UserId);
    }
}
