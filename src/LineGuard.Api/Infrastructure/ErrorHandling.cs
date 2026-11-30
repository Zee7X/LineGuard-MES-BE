using FluentValidation;
using LineGuard.Application.Common;
using LineGuard.Application.Security;
using LineGuard.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace LineGuard.Api.Infrastructure;

/// <summary>
/// RFC 7807 responses. Clients only see safe messages plus a correlation id; stack traces, SQL and table names
/// stay in the internal log.
/// </summary>
public sealed class GlobalExceptionHandler(IProblemDetailsService problemDetails, ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        ProblemDetails problem;
        switch (exception)
        {
            case AppException app:
                logger.LogInformation("Business rule {ErrorCode}: {Message}", app.ErrorCode, app.Message);
                problem = new ProblemDetails { Status = app.StatusCode, Title = app.Message, Type = TypeFor(app.ErrorCode) };
                problem.Extensions["code"] = app.ErrorCode;
                foreach (var (k, v) in app.Extensions) problem.Extensions[k] = v;
                break;
            case DbUpdateConcurrencyException:
                logger.LogWarning(exception, "Optimistic concurrency conflict");
                problem = new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = "The record was changed by another user. Reload and try again.",
                    Type = TypeFor("CONCURRENCY_CONFLICT"),
                };
                problem.Extensions["code"] = "CONCURRENCY_CONFLICT";
                break;
            case BadHttpRequestException bad:
                problem = new ProblemDetails { Status = bad.StatusCode, Title = "Malformed request.", Type = TypeFor("BAD_REQUEST") };
                problem.Extensions["code"] = "BAD_REQUEST";
                break;
            case OperationCanceledException when context.RequestAborted.IsCancellationRequested:
                return true;
            default:
                logger.LogError(exception, "Unhandled exception");
                problem = new ProblemDetails
                {
                    Status = StatusCodes.Status500InternalServerError,
                    Title = "An unexpected error occurred. Contact support with the correlation id.",
                    Type = TypeFor("INTERNAL_ERROR"),
                };
                problem.Extensions["code"] = "INTERNAL_ERROR";
                break;
        }

        context.Response.StatusCode = problem.Status!.Value;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem, Exception = exception });
    }

    public static string TypeFor(string code) => $"https://lineguard.mes/errors/{code.ToLowerInvariant().Replace('_', '-')}";
}

/// <summary>Runs FluentValidation for every action argument that has a validator (DTO / request records only).</summary>
public sealed class FluentValidationFilter(IServiceProvider services) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        foreach (var argument in context.ActionArguments.Values)
        {
            if (argument is null) continue;
            var validatorType = typeof(IValidator<>).MakeGenericType(argument.GetType());
            if (services.GetService(validatorType) is not IValidator validator) continue;

            var result = await validator.ValidateAsync(new ValidationContext<object>(argument), context.HttpContext.RequestAborted);
            if (result.IsValid) continue;

            var errors = result.Errors
                .GroupBy(e => string.IsNullOrEmpty(e.PropertyName) ? "request" : char.ToLowerInvariant(e.PropertyName[0]) + e.PropertyName[1..])
                .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray());
            var problem = new ValidationProblemDetails(errors)
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "One or more validation errors occurred.",
                Type = GlobalExceptionHandler.TypeFor("VALIDATION_FAILED"),
            };
            problem.Extensions["code"] = "VALIDATION_FAILED";
            context.Result = new BadRequestObjectResult(problem);
            return;
        }

        await next();
    }
}

/// <summary>Writes every 401/403 to the security log (BRD acceptance criterion 3) with a ProblemDetails body.</summary>
public sealed class AuditingAuthorizationResultHandler(IProblemDetailsService problemDetails) : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Succeeded)
        {
            await _default.HandleAsync(next, context, policy, authorizeResult);
            return;
        }

        var security = context.RequestServices.GetRequiredService<ISecurityEventLogger>();
        var forbidden = authorizeResult.Forbidden;
        security.Log(forbidden ? "ACCESS_DENIED_403" : "UNAUTHENTICATED_401",
            $"{context.Request.Method} {context.Request.Path} denied.", critical: forbidden);

        if (forbidden) await context.ForbidAsync();
        else await context.ChallengeAsync();

        if (!context.Response.HasStarted)
        {
            var problem = new ProblemDetails
            {
                Status = context.Response.StatusCode,
                Title = forbidden ? "You do not have permission to perform this action." : "Authentication is required.",
                Type = GlobalExceptionHandler.TypeFor(forbidden ? "FORBIDDEN" : "UNAUTHENTICATED"),
            };
            problem.Extensions["code"] = forbidden ? "FORBIDDEN" : "UNAUTHENTICATED";
            await problemDetails.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problem });
        }
    }
}

public static class ProblemDetailsSetup
{
    public static void Customize(ProblemDetailsContext ctx)
    {
        ctx.ProblemDetails.Instance = null;
        ctx.ProblemDetails.Extensions.Remove("traceId");
        if (ctx.HttpContext.Items[HttpCurrentUser.CorrelationIdItem] is string id) ctx.ProblemDetails.Extensions["correlationId"] = id;
        // Never surface exception details, even in Development.
        ctx.ProblemDetails.Detail = null;
        ctx.ProblemDetails.Extensions.Remove("exception");
    }
}
