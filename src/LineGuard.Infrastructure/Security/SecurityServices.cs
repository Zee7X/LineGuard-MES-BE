using System.Globalization;
using System.Security.Claims;
using LineGuard.Application.Common;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LineGuard.Infrastructure.Security;

/// <summary>Caller context from the HTTP request. Outside a request (background workers) it is the SYSTEM user.</summary>
public sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    public const string DeviceIdHeader = "X-Device-Id";
    public const string CorrelationIdItem = "CorrelationId";

    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public Guid? UserId => Guid.TryParse(Principal?.FindFirstValue(LineGuardClaims.Subject), out var id) && IsAuthenticated ? id : null;

    public string? EmployeeId => IsAuthenticated ? Principal?.FindFirstValue(LineGuardClaims.EmployeeId) : null;

    public UserRole? Role => IsAuthenticated && Enum.TryParse<UserRole>(Principal?.FindFirstValue(LineGuardClaims.Role), out var r) ? r : null;

    public ShiftCode? Shift =>
        IsAuthenticated && int.TryParse(Principal?.FindFirstValue(LineGuardClaims.Shift), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
            && Enum.IsDefined(typeof(ShiftCode), s)
            ? (ShiftCode)s
            : null;

    public string? IpAddress => accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();

    public string? DeviceId
    {
        get
        {
            var value = accessor.HttpContext?.Request.Headers[DeviceIdHeader].ToString();
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            return value.Length <= 64 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.') ? value : null;
        }
    }

    public string? CorrelationId => accessor.HttpContext?.Items[CorrelationIdItem] as string;
}

public sealed class SecurityEventLogger(ILoggerFactory loggerFactory, ICurrentUser currentUser) : ISecurityEventLogger
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("LineGuard.Security");

    public void Log(string eventType, string message, Guid? userId = null, string? employeeId = null, bool critical = false)
    {
        var level = critical ? LogLevel.Warning : LogLevel.Information;
        if (eventType.EndsWith("_FAILED", StringComparison.Ordinal) || eventType.EndsWith("_REJECTED", StringComparison.Ordinal))
            level = LogLevel.Warning;

        _logger.Log(level,
            "SECURITY {SecurityEvent}: {SecurityMessage} UserId={UserId} EmployeeId={EmployeeId} Ip={ClientIp} Device={DeviceId}",
            eventType, message, userId ?? currentUser.UserId, employeeId ?? currentUser.EmployeeId, currentUser.IpAddress, currentUser.DeviceId);
    }
}

public sealed class MemorySessionRevocationList(IMemoryCache cache, IOptions<JwtOptions> jwt) : ISessionRevocationList
{
    public void Revoke(Guid sessionFamilyId) =>
        cache.Set(Key(sessionFamilyId), true, TimeSpan.FromMinutes(jwt.Value.AccessTokenMinutes + 1));

    public bool IsRevoked(Guid sessionFamilyId) => cache.TryGetValue(Key(sessionFamilyId), out _);

    private static string Key(Guid id) => $"revoked-session:{id}";
}
