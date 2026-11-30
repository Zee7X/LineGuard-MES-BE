using System.Security.Cryptography;
using System.Text;
using LineGuard.Application.Common;
using LineGuard.Application.Security;
using LineGuard.Domain;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace LineGuard.Infrastructure.Security;

public static class LineGuardClaims
{
    public const string Subject = JwtRegisteredClaimNames.Sub;
    public const string EmployeeId = "eid";
    public const string Name = "name";
    public const string Role = "role";
    public const string Shift = "shift";
    public const string SessionId = "sid";
}

public sealed class JwtTokenService(IOptions<JwtOptions> options, TimeProvider clock) : ITokenService
{
    public const int MinimumKeyBytes = 32; // 256-bit HS256 key

    public static SymmetricSecurityKey CreateSigningKey(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        if (bytes.Length < MinimumKeyBytes)
        {
            throw new InvalidOperationException(
                $"Jwt:SigningKey must be at least {MinimumKeyBytes * 8} bits. Configure it with user-secrets or an environment variable.");
        }
        return new SymmetricSecurityKey(bytes);
    }

    public (string Token, DateTime ExpiresAtUtc) CreateAccessToken(User user, ShiftCode? shift, Guid sessionFamilyId)
    {
        var o = options.Value;
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(o.AccessTokenMinutes);

        var claims = new Dictionary<string, object>
        {
            [LineGuardClaims.Subject] = user.Id.ToString(),
            [LineGuardClaims.EmployeeId] = user.EmployeeId,
            [LineGuardClaims.Name] = user.FullName,
            [LineGuardClaims.Role] = user.Role.ToString(),
            [LineGuardClaims.SessionId] = sessionFamilyId.ToString(),
            [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString(),
        };
        if (shift is not null) claims[LineGuardClaims.Shift] = ((int)shift).ToString(System.Globalization.CultureInfo.InvariantCulture);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = o.Issuer,
            Audience = o.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = expires,
            Claims = claims,
            SigningCredentials = new SigningCredentials(CreateSigningKey(o.SigningKey), SecurityAlgorithms.HmacSha256),
        };
        return (new JsonWebTokenHandler().CreateToken(descriptor), expires);
    }

    public string CreateOpaqueToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(64));

    public string Hash(string opaqueToken) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(opaqueToken))).ToLowerInvariant();
}
