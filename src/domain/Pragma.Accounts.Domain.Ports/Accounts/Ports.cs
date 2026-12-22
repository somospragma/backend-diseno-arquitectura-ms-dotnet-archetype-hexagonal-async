using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Distributed account cache (cache-aside). A cache failure must not break the flow.</summary>
public interface ICacheGateway
{
    Task<Versioned<Account>?> GetAsync(string id, CancellationToken cancellationToken);

    Task SetAsync(Versioned<Account> account, CancellationToken cancellationToken);

    Task EvictAsync(string id, CancellationToken cancellationToken);
}

/// <summary>Records a domain event raised by an aggregate. The implementation writes it to the transactional outbox.</summary>
public interface IEventPublisher
{
    Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken);
}

/// <summary>Runs several persistence operations in one atomic transaction (state change + outbox event).</summary>
public interface IUnitOfWork
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken);
}

/// <summary>Read/update side of the transactional outbox, used by the dispatcher.</summary>
public interface IOutboxStore
{
    /// <summary>Pending entries whose next attempt is due, oldest first.</summary>
    Task<IReadOnlyList<OutboxEntry>> FetchDueAsync(int batchSize, DateTimeOffset now, CancellationToken cancellationToken);

    Task MarkSentAsync(string id, DateTimeOffset now, CancellationToken cancellationToken);

    Task MarkRetryAsync(string id, int attempts, DateTimeOffset nextAttemptAt, string error, CancellationToken cancellationToken);

    /// <summary>Gives up on an entry after too many attempts. It stays in the table for manual replay (see runbook).</summary>
    Task MarkDeadLetteredAsync(string id, int attempts, string error, CancellationToken cancellationToken);
}

/// <summary>Message broker. Sends one outbox entry; a failure is reported as a TechnicalException.</summary>
public interface IEventBroker
{
    Task SendAsync(OutboxEntry entry, CancellationToken cancellationToken);
}

/// <summary>Persistent store of Idempotency-Key reservations and the response of the first request.</summary>
public interface IIdempotencyStore
{
    Task<IdempotencyEntry?> FindAsync(string ownerId, string key, CancellationToken cancellationToken);

    /// <summary>Atomically reserves the key. Returns false if it already exists (unique constraint).</summary>
    Task<bool> TryReserveAsync(string ownerId, string key, string requestHash, CancellationToken cancellationToken);

    Task CompleteAsync(string ownerId, string key, int statusCode, string responseBody, string? location, CancellationToken cancellationToken);

    /// <summary>Removes a reservation after a failed request so the client can retry.</summary>
    Task ReleaseAsync(string ownerId, string key, CancellationToken cancellationToken);
}

/// <summary>External credit score provider.</summary>
public interface ICreditScoreGateway
{
    Task<CreditScore> GetAsync(string accountId, CancellationToken cancellationToken);
}

/// <summary>
/// Records the broker messages already processed by a consumer (de-duplication by message id).
/// Used by the optional consumer worker (profile consumer).
/// </summary>
public interface IProcessedMessageStore
{
    /// <summary>Atomically marks the message as processed. Returns false when it was already marked.</summary>
    Task<bool> TryMarkProcessedAsync(string messageId, CancellationToken cancellationToken);

    /// <summary>Removes the mark after a failed processing so the broker redelivery can retry it.</summary>
    Task UnmarkAsync(string messageId, CancellationToken cancellationToken);
}

/// <summary>Read model fed by the events the consumer receives (profile consumer).</summary>
public interface IAccountProjectionStore
{
    Task ProjectAsync(IncomingAccountEvent accountEvent, CancellationToken cancellationToken);
}
