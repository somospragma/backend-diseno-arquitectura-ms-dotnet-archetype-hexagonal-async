namespace Pragma.Accounts.Domain.Model.Exceptions;

/// <summary>Stable business code: consumers react to the Code, never to the message.</summary>
public sealed record ErrorCode(string Code, string DefaultMessage);

/// <summary>Versioned catalog of error codes. Stable across releases.</summary>
public static class ErrorCatalog
{
    public static readonly ErrorCode AccountNotFound = new("ACC-404-001", "Account not found");
    public static readonly ErrorCode AccountAlreadyExists = new("ACC-409-001", "Account already exists");
    public static readonly ErrorCode IdempotencyRequestInProgress = new("ACC-409-002", "A request with the same Idempotency-Key is still being processed");
    public static readonly ErrorCode AccountInvalidState = new("ACC-422-001", "Account is in an invalid state for this operation");
    public static readonly ErrorCode IdempotencyKeyReused = new("ACC-422-002", "The Idempotency-Key was already used with a different request");
    public static readonly ErrorCode ValidationError = new("ACC-400-001", "Request validation failed");
    public static readonly ErrorCode Forbidden = new("ACC-403-001", "The caller is not allowed to access this resource");
    public static readonly ErrorCode PreconditionFailed = new("ACC-412-001", "The resource was modified by someone else (stale If-Match)");
    public static readonly ErrorCode PreconditionRequired = new("ACC-428-001", "The If-Match header is required for this operation");
    public static readonly ErrorCode TooManyRequests = new("ACC-429-001", "Too many requests");
    public static readonly ErrorCode EventPublisherUnavailable = new("ACC-503-001", "Event publisher unavailable");
    public static readonly ErrorCode CreditScoreUnavailable = new("ACC-503-002", "Credit score provider unavailable");
    public static readonly ErrorCode DatabaseUnavailable = new("ACC-503-003", "Database unavailable");
    public static readonly ErrorCode UnexpectedError = new("ACC-500-001", "Unexpected error");
}

/// <summary>Base class of the domain exceptions.</summary>
public abstract class DomainException : Exception
{
    protected DomainException(ErrorCode error, string? message = null, Exception? innerException = null)
        : base(message ?? error?.DefaultMessage, innerException)
    {
        ArgumentNullException.ThrowIfNull(error);
        Error = error;
    }

    public ErrorCode Error { get; }
}

/// <summary>Violated business rule: an expected error the client can recover from.</summary>
public class BusinessException(ErrorCode error, string? message = null) : DomainException(error, message);

/// <summary>Technical failure (dependency down, timeout): not the client's fault.</summary>
public class TechnicalException(ErrorCode error, string? message = null, Exception? innerException = null)
    : DomainException(error, message, innerException);

/// <summary>The requested account does not exist (or was soft deleted).</summary>
public sealed class AccountNotFoundException(string accountId)
    : BusinessException(ErrorCatalog.AccountNotFound, $"Account {accountId} not found")
{
    public string AccountId { get; } = accountId;
}

/// <summary>The caller is authenticated but is neither the owner of the resource nor an administrator.</summary>
public sealed class ForbiddenException(string? message = null) : BusinessException(ErrorCatalog.Forbidden, message);

/// <summary>Optimistic concurrency failure: the stored version differs from the one the caller saw.</summary>
public sealed class ConcurrencyException(string? message = null) : BusinessException(ErrorCatalog.PreconditionFailed, message);
