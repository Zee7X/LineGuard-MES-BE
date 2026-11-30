using LineGuard.Domain;

namespace LineGuard.Application.Security;

public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string password, string encodedHash);
}

public interface ITokenService
{
    (string Token, DateTime ExpiresAtUtc) CreateAccessToken(User user, ShiftCode? shift, Guid sessionFamilyId);

    /// <summary>Creates a cryptographically random opaque token (refresh / signature tokens).</summary>
    string CreateOpaqueToken();

    /// <summary>SHA-256 hex digest, used to store opaque tokens without keeping the raw value.</summary>
    string Hash(string opaqueToken);
}

/// <summary>Critical actions that require an electronic signature (password re-entry).</summary>
public enum SignaturePurpose
{
    WEIGHT_OVERRIDE,
    QC_DECISION,
    MASTER_DATA_CHANGE,
    SESSION_UNLOCK,
}

public sealed record SignerInfo(Guid UserId, string EmployeeId, string FullName, UserRole Role, DateTime SignedAtUtc);

public interface ISignatureService
{
    /// <summary>
    /// Verifies the signer's password and issues a short-lived, single-use signature token bound to the purpose.
    /// When <paramref name="employeeId"/> is null the current user signs; otherwise another user co-signs
    /// (e.g. a supervisor approving an override at the operator's station).
    /// </summary>
    Task<(string Token, DateTime ExpiresAtUtc, SignerInfo Signer)> SignAsync(
        string? employeeId, string password, SignaturePurpose purpose, CancellationToken ct);

    /// <summary>Consumes a signature token. Throws if missing, expired, already used, or for another purpose.</summary>
    SignerInfo Consume(string? signatureToken, SignaturePurpose purpose);
}

/// <summary>Writes security-relevant events (failed logins, lockouts, token reuse, 401/403) to the security log.</summary>
public interface ISecurityEventLogger
{
    void Log(string eventType, string message, Guid? userId = null, string? employeeId = null, bool critical = false);
}

/// <summary>
/// Session families whose access tokens must be rejected before their natural expiry (logout, token reuse,
/// account disabled). Entries only need to live as long as the access-token lifetime.
/// </summary>
public interface ISessionRevocationList
{
    void Revoke(Guid sessionFamilyId);
    bool IsRevoked(Guid sessionFamilyId);
}
