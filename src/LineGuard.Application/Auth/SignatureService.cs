using System.Collections.Concurrent;
using LineGuard.Application.Common;
using LineGuard.Application.Security;
using Microsoft.Extensions.Options;

namespace LineGuard.Application.Auth;

/// <summary>
/// Electronic signatures (21 CFR Part 11 style): the signer re-enters their password, receives a single-use token
/// bound to one purpose, and the critical action consumes it. Only the token hash is kept, in memory.
/// </summary>
public sealed class SignatureService(
    AuthService auth,
    ICurrentUser currentUser,
    ITokenService tokens,
    SignatureTokenStore store,
    ISecurityEventLogger securityLog,
    IOptions<SecurityOptions> options,
    TimeProvider clock) : ISignatureService
{
    public async Task<(string Token, DateTime ExpiresAtUtc, SignerInfo Signer)> SignAsync(
        string? employeeId, string password, SignaturePurpose purpose, CancellationToken ct)
    {
        var currentUserId = currentUser.RequireUserId();
        var signerEmployeeId = string.IsNullOrWhiteSpace(employeeId)
            ? currentUser.EmployeeId ?? throw new AuthenticationFailedException("UNAUTHENTICATED", "Authentication is required.")
            : AuthService.NormalizeEmployeeId(employeeId);

        // Unlocking an idle session must be done by the session owner, never by a co-signer.
        if (purpose == SignaturePurpose.SESSION_UNLOCK && signerEmployeeId != currentUser.EmployeeId)
        {
            throw new ForbiddenException("SIGNER_MISMATCH", "Only the session owner can unlock this session.");
        }

        var user = await auth.VerifyCredentialsAsync(signerEmployeeId, password, "ESIGN", ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now.AddSeconds(options.Value.SignatureTokenSeconds);
        var signer = new SignerInfo(user.Id, user.EmployeeId, user.FullName, user.Role, now);
        var raw = tokens.CreateOpaqueToken();
        store.Put(tokens.Hash(raw), new SignatureTokenStore.Entry(signer, purpose, expires));

        securityLog.Log("ESIGN_ISSUED",
            $"Signature for {purpose} issued{(user.Id != currentUserId ? " (co-signature)" : string.Empty)}.",
            user.Id, user.EmployeeId);
        return (raw, expires, signer);
    }

    public SignerInfo Consume(string? signatureToken, SignaturePurpose purpose)
    {
        if (string.IsNullOrWhiteSpace(signatureToken))
        {
            throw new ForbiddenException("SIGNATURE_REQUIRED", "This action requires an electronic signature.");
        }

        var entry = store.Take(tokens.Hash(signatureToken));
        var now = clock.GetUtcNow().UtcDateTime;
        if (entry is null || entry.ExpiresAtUtc <= now || entry.Purpose != purpose)
        {
            securityLog.Log("ESIGN_REJECTED", $"Invalid, expired or mismatched signature for {purpose}.", currentUser.UserId);
            throw new ForbiddenException("SIGNATURE_INVALID", "Electronic signature is invalid or expired. Please sign again.");
        }

        return entry.Signer with { SignedAtUtc = now };
    }
}

/// <summary>Singleton in-memory store for pending signature tokens (keyed by SHA-256 hash).</summary>
public sealed class SignatureTokenStore(TimeProvider clock)
{
    public sealed record Entry(SignerInfo Signer, SignaturePurpose Purpose, DateTime ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public void Put(string hash, Entry entry)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var (key, value) in _entries)
        {
            if (value.ExpiresAtUtc <= now) _entries.TryRemove(key, out _);
        }
        _entries[hash] = entry;
    }

    /// <summary>Atomically removes and returns the entry so a token can never be used twice.</summary>
    public Entry? Take(string hash) => _entries.TryRemove(hash, out var entry) ? entry : null;
}
