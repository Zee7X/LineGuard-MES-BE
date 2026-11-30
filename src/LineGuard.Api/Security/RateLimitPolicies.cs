using System.Globalization;
using System.Threading.RateLimiting;
using LineGuard.Api.Infrastructure;
using LineGuard.Application.Security;
using LineGuard.Infrastructure.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LineGuard.Api.Security;

public sealed class RateLimitOptions
{
    public const string Section = "RateLimiting";
    public int LoginPermitsPerMinute { get; set; } = 5;
    public int AuthAnonymousPermitsPerMinute { get; set; } = 30;
    public int ApiPermitsPerMinute { get; set; } = 120;
}

/// <summary>PRD §3.5: login 5/min per IP, operational API 120/min per user.</summary>
public static class RateLimitPolicies
{
    public const string Login = "login";
    public const string AuthAnonymous = "auth-anonymous";
    public const string Api = "api";

    public static IServiceCollection AddLineGuardRateLimiting(this IServiceCollection services, IConfiguration config)
    {
        var o = config.GetSection(RateLimitOptions.Section).Get<RateLimitOptions>() ?? new RateLimitOptions();

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.AddPolicy(Login, ctx => RateLimitPartition.GetFixedWindowLimiter(
                $"login:{ClientIp(ctx)}", _ => Window(o.LoginPermitsPerMinute)));

            options.AddPolicy(AuthAnonymous, ctx => RateLimitPartition.GetFixedWindowLimiter(
                $"auth:{ClientIp(ctx)}", _ => Window(o.AuthAnonymousPermitsPerMinute)));

            options.AddPolicy(Api, ctx =>
            {
                var user = ctx.User.FindFirst(LineGuardClaims.Subject)?.Value;
                var key = user is not null ? $"user:{user}" : $"ip:{ClientIp(ctx)}";
                return RateLimitPartition.GetFixedWindowLimiter(key, _ => Window(o.ApiPermitsPerMinute));
            });

            options.OnRejected = async (context, ct) =>
            {
                var http = context.HttpContext;
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    http.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }
                http.RequestServices.GetRequiredService<ISecurityEventLogger>()
                    .Log("RATE_LIMITED", $"{http.Request.Method} {http.Request.Path} rate limited.");

                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too many requests. Please slow down.",
                    Type = GlobalExceptionHandler.TypeFor("RATE_LIMITED"),
                };
                problem.Extensions["code"] = "RATE_LIMITED";
                await http.RequestServices.GetRequiredService<IProblemDetailsService>()
                    .TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem });
            };
        });
        return services;
    }

    private static FixedWindowRateLimiterOptions Window(int permits) => new()
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true,
    };

    private static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
