namespace LineGuard.Application.Common;

/// <summary>
/// Expected business errors. Messages are safe to return to clients; never put internal details in them.
/// </summary>
public abstract class AppException(string errorCode, string message, int statusCode) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
    public int StatusCode { get; } = statusCode;
    public IDictionary<string, object?> Extensions { get; } = new Dictionary<string, object?>();
}

public sealed class NotFoundException(string entity, object id)
    : AppException("NOT_FOUND", $"{entity} '{id}' was not found.", 404);

public sealed class ConflictException(string errorCode, string message) : AppException(errorCode, message, 409);

public sealed class BusinessRuleException(string errorCode, string message) : AppException(errorCode, message, 422);

public sealed class ForbiddenException(string errorCode, string message) : AppException(errorCode, message, 403);

public sealed class AuthenticationFailedException(string errorCode, string message) : AppException(errorCode, message, 401);
