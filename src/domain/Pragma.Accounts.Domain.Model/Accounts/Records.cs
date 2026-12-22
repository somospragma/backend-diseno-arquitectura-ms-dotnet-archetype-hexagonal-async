namespace Pragma.Accounts.Domain.Model.Accounts;

// Types of the Accounts bounded context that are not part of the Account aggregate (see docs/adr/0008-ddd-tactico.md).

/// <summary>Identity of the caller as seen by the domain (resolved from the validated token).</summary>
/// <param name="Id">Object id (oid claim) of the authenticated principal.</param>
/// <param name="IsAdmin">True when the principal holds the Accounts.Admin app role.</param>
public sealed record Caller(string Id, bool IsAdmin);

/// <summary>Data needed to open an account.</summary>
public sealed record NewAccount(string HolderName, string Email, string AccountType, decimal Balance);

/// <summary>Full replacement of an account (HTTP PUT).</summary>
public sealed record AccountChanges(string HolderName, string Email, string AccountType, decimal Balance, string Status);

/// <summary>Partial update (HTTP PATCH): null or blank fields are left untouched.</summary>
public sealed record AccountPatch(
    string? HolderName = null,
    string? Email = null,
    string? AccountType = null,
    decimal? Balance = null,
    string? Status = null);

/// <summary>Search criteria (HTTP QUERY). Null fields do not filter. OwnerId is set by the use cases.</summary>
public sealed record AccountSearchCriteria(
    string? Status = null,
    string? AccountType = null,
    string? HolderName = null,
    string? OwnerId = null);

/// <summary>A page of results using keyset (cursor) pagination.</summary>
/// <param name="Items">Items of the page.</param>
/// <param name="NextCursor">Id of the last item when more results exist; otherwise null.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Credit score obtained from an external provider.</summary>
public sealed record CreditScore(string AccountId, int Score, string Rating);

/// <summary>An event stored in the transactional outbox, waiting to be sent to the broker.</summary>
public sealed record OutboxEntry(string Id, string Type, string Payload, string? CorrelationId, DateTimeOffset OccurredAt, int Attempts);

/// <summary>Dispatch policy of the outbox: batch size, retries and exponential backoff.</summary>
public sealed record OutboxPolicy(int BatchSize, int MaxAttempts, TimeSpan BaseDelay, TimeSpan MaxDelay);

/// <summary>Outcome of one dispatch cycle.</summary>
public sealed record OutboxDispatchResult(int Sent, int Retried, int DeadLettered);

/// <summary>State of an Idempotency-Key. StatusCode is null while the first request is still running.</summary>
public sealed record IdempotencyEntry(string OwnerId, string Key, string RequestHash, int? StatusCode, string? ResponseBody, string? Location);
/// <summary>An account event received from the broker (profile consumer). It mirrors the published message contract.</summary>
/// <param name="MessageId">Broker message id (the event id): used to de-duplicate redeliveries.</param>
/// <param name="EventType">One of the codes of the published event types (for example ACCOUNT_CREATED).</param>
/// <param name="AccountId">Affected account.</param>
/// <param name="OccurredAt">Event time (UTC).</param>
/// <param name="SchemaVersion">Version of the event contract the producer used.</param>
public sealed record IncomingAccountEvent(string MessageId, string EventType, string AccountId, DateTimeOffset OccurredAt, string SchemaVersion);
/// <summary>Answer of the processed-message store when a consumer asks to reserve a message.</summary>
public enum MessageReservation
{
    /// <summary>The caller owns the message now and must complete or release it.</summary>
    Reserved,

    /// <summary>The message was processed before: acknowledge it without running anything.</summary>
    AlreadyProcessed,

    /// <summary>Another delivery holds it and its lease has not expired: try again later.</summary>
    InProgress,
}

/// <summary>Result of handling an incoming account event.</summary>
public enum EventHandlingOutcome
{
    /// <summary>The event was projected.</summary>
    Processed,

    /// <summary>The message id was already processed: the redelivery was ignored.</summary>
    Duplicate,

    /// <summary>Another delivery holds the message: nothing was projected and it must be delivered again later.</summary>
    InProgress,
}
