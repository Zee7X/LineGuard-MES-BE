using System.Security.Authentication;
using System.Text.Json.Serialization;
using LineGuard.Api.Hubs;
using LineGuard.Api.Infrastructure;
using LineGuard.Api.Security;
using LineGuard.Application;
using LineGuard.Application.Common;
using LineGuard.Application.Monitoring;
using LineGuard.Application.Realtime;
using LineGuard.Application.Security;
using LineGuard.Infrastructure;
using LineGuard.Infrastructure.Persistence;
using LineGuard.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;
using Serilog;

// Static logger only covers startup failures; the host gets its own configured logger (also safe for test hosts).
Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((ctx, services, cfg) => cfg
        .ReadFrom.Configuration(ctx.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext(), preserveStaticLogger: true);

    builder.WebHost.ConfigureKestrel(k =>
    {
        k.AddServerHeader = false;
        k.ConfigureHttpsDefaults(https => https.SslProtocols = SslProtocols.Tls13);
    });

    var config = builder.Configuration;
    builder.Services.AddApplication();
    builder.Services.AddInfrastructure(config);
    builder.Services.AddSingleton<IRealtimeNotifier, SignalRRealtimeNotifier>();

    // ---------- Authentication (JWT bearer, HS256 >= 256-bit) ----------
    var jwt = config.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
    var signingKey = JwtTokenService.CreateSigningKey(jwt.SigningKey); // fails fast if missing/too short
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;
        o.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = LineGuardClaims.Name,
            RoleClaimType = LineGuardClaims.Role,
        };
        o.Events = new JwtBearerEvents
        {
            // Browsers/WebSocket clients cannot set headers on the upgrade request; accept the token from the query
            // string for the hub only. Request logging records the path without the query string.
            OnMessageReceived = ctx =>
            {
                var token = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                {
                    ctx.Token = token;
                }
                return Task.CompletedTask;
            },
            OnTokenValidated = ctx =>
            {
                var sid = ctx.Principal?.FindFirst(LineGuardClaims.SessionId)?.Value;
                var revocations = ctx.HttpContext.RequestServices.GetRequiredService<ISessionRevocationList>();
                if (!Guid.TryParse(sid, out var family) || revocations.IsRevoked(family))
                {
                    ctx.Fail("Session revoked.");
                }
                return Task.CompletedTask;
            },
            OnAuthenticationFailed = ctx =>
            {
                ctx.HttpContext.RequestServices.GetRequiredService<ISecurityEventLogger>()
                    .Log("TOKEN_REJECTED", $"Bearer token rejected: {ctx.Exception.GetType().Name}.");
                return Task.CompletedTask;
            },
        };
    });
    builder.Services.AddAuthorization(Policies.Configure);
    builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, AuditingAuthorizationResultHandler>();

    // ---------- API ----------
    builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = ProblemDetailsSetup.Customize);
    builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
    builder.Services.AddScoped<FluentValidationFilter>();
    builder.Services.AddControllers(o => o.Filters.AddService<FluentValidationFilter>())
        .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    builder.Services.AddSignalR(o =>
        {
            o.MaximumReceiveMessageSize = 32 * 1024;
            o.EnableDetailedErrors = false;
        })
        .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    builder.Services.AddLineGuardRateLimiting(config);
    builder.Services.AddHealthChecks().AddDbContextCheck<LineGuardDbContext>();

    var allowedOrigins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    {
        // Native Flutter clients do not need CORS; only explicitly listed internal web origins are allowed.
        if (allowedOrigins.Length > 0) p.WithOrigins(allowedOrigins).WithMethods("GET", "POST", "PUT", "DELETE").AllowAnyHeader();
    }));

    if (builder.Environment.IsDevelopment())
    {
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(o =>
        {
            o.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
            {
                Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
            });
            o.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
            {
                [new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                {
                    Reference = new Microsoft.OpenApi.Models.OpenApiReference { Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme, Id = "Bearer" },
                }] = [],
            });
        });
    }

    // Behind a TLS-terminating reverse proxy (Render, Fly, nginx): trust X-Forwarded-For/Proto so client IPs,
    // rate limiting and HTTPS detection are correct. Enable only when the proxy is the sole entry point.
    var behindProxy = config.GetValue("ForwardedHeaders:Enabled", false);
    if (behindProxy)
    {
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownNetworks.Clear();
            o.KnownProxies.Clear();
        });
    }

    var app = builder.Build();

    if (behindProxy) app.UseForwardedHeaders();
    app.UseMiddleware<CorrelationIdMiddleware>();
    app.UseSerilogRequestLogging(o =>
    {
        // RequestPath excludes the query string, so hub access tokens never reach the access log.
        o.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
        o.EnrichDiagnosticContext = (diag, http) =>
        {
            diag.Set("ClientIp", http.Connection.RemoteIpAddress?.ToString());
            diag.Set("UserId", http.User.FindFirst(LineGuardClaims.Subject)?.Value);
        };
    });
    app.UseExceptionHandler();
    app.UseStatusCodePages();
    app.UseMiddleware<SecurityHeadersMiddleware>();

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }
    else
    {
        app.UseHsts();
    }
    if (config.GetValue("Https:Redirect", !app.Environment.IsDevelopment())) app.UseHttpsRedirection();

    app.UseCors();
    app.UseAuthentication();
    // Signed-in API usage wakes the simulator (Simulator:IdleAfterMinutes). Anonymous traffic, /alive and /health
    // do not, so bots or keep-alive pings cannot keep the database awake.
    app.Use((ctx, next) =>
    {
        if (ctx.User.Identity?.IsAuthenticated == true) ctx.RequestServices.GetRequiredService<PlantActivityTracker>().Touch();
        return next(ctx);
    });
    app.UseRateLimiter();
    app.UseAuthorization();

    app.MapControllers();
    app.MapHub<PlantHub>("/hubs/plant", o => o.CloseOnAuthenticationExpiration = true);
    app.MapHealthChecks("/health").AllowAnonymous().DisableRateLimiting();
    // Liveness for keep-alive pings (cron-job.org): no database access, so the database can still scale to zero.
    app.MapGet("/alive", () => Results.Text("alive")).AllowAnonymous().DisableRateLimiting();

    await app.Services.InitializeDatabaseAsync(config);
    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException && ex.Source != "Microsoft.EntityFrameworkCore.Design")
{
    Log.Fatal(ex, "LineGuard API terminated unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

public partial class Program;
