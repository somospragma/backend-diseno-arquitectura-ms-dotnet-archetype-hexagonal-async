using System.Collections.Concurrent;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Tests.TestSupport;

/// <summary>In-memory IAccountRepository with the same semantics as the EF adapter (soft delete, versions, keyset pages).</summary>
public sealed class InMemoryAccountRepository : IAccountRepository
{
    private readonly ConcurrentDictionary<string, (Account Account, long Version)> _store = new();

    public int SaveCount { get; private set; }

    public Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken)
    {
        if (!_store.TryAdd(account.Id.Value, (Snapshot(account), 1)))
        {
            throw new ConcurrencyException();
        }

        SaveCount++;
        return Task.FromResult(new Versioned<Account>(Snapshot(account), TestData.Rev(1)));
    }

    public Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken)
    {
        var id = account.Id.Value;
        if (!_store.TryGetValue(id, out var existing) || TestData.Rev(existing.Version) != expected
            || !_store.TryUpdate(id, (Snapshot(account), existing.Version + 1), existing))
        {
            throw new ConcurrencyException();
        }

        SaveCount++;
        return Task.FromResult(new Versioned<Account>(Snapshot(account), TestData.Rev(existing.Version + 1)));
    }

    public Task<Versioned<Account>?> FindByIdAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(_store.TryGetValue(id, out var stored) && stored.Account.DeletedAt is null
            ? new Versioned<Account>(Snapshot(stored.Account), TestData.Rev(stored.Version))
            : null);

    public Task<bool> ExistsByIdAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(_store.TryGetValue(id, out var stored) && stored.Account.DeletedAt is null);

    public Task<Page<Account>> SearchAsync(AccountSearchCriteria criteria, string? afterId, int limit, CancellationToken cancellationToken)
    {
        var query = _store.Values.Select(v => v.Account).Where(a => a.DeletedAt is null)
            .Where(a => criteria.OwnerId is null || a.OwnerId == criteria.OwnerId)
            .Where(a => criteria.Status is null || a.Status.ToCode() == criteria.Status)
            .Where(a => criteria.AccountType is null || a.AccountType == criteria.AccountType)
            .Where(a => criteria.HolderName is null || a.HolderName.Contains(criteria.HolderName, StringComparison.Ordinal))
            .Where(a => afterId is null || string.CompareOrdinal(a.Id.Value, afterId) > 0)
            .OrderBy(a => a.Id.Value, StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();
        var items = query.Take(limit).ToList();
        return Task.FromResult(new Page<Account>(items, query.Count > limit ? items[^1].Id.Value : null));
    }

    private static Account Snapshot(Account account) => Account.Restore(
        account.Id.Value,
        account.HolderName,
        account.Email.Value,
        account.AccountType,
        account.Balance.Amount,
        account.Status.ToCode(),
        account.CreatedAt,
        account.OwnerId,
        account.DeletedAt);
}

public sealed class NoCache : ICacheGateway
{
    public Task<Versioned<Account>?> GetAsync(string id, CancellationToken cancellationToken) => Task.FromResult<Versioned<Account>?>(null);

    public Task SetAsync(Versioned<Account> account, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task EvictAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class RecordingPublisher : IEventPublisher
{
    private readonly List<IDomainEvent> _events = [];

    public IReadOnlyList<IDomainEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        lock (_events)
        {
            _events.Add(domainEvent);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Unit of work that just runs the action (no real transaction).</summary>
public sealed class PassthroughUnitOfWork : IUnitOfWork
{
    public int Executions { get; private set; }

    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        Executions++;
        return action(cancellationToken);
    }
}

public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly ConcurrentDictionary<(string Owner, string Key), IdempotencyEntry> _entries = new();

    public int Count => _entries.Count;

    public Task<IdempotencyEntry?> FindAsync(string ownerId, string key, CancellationToken cancellationToken) =>
        Task.FromResult(_entries.TryGetValue((ownerId, key), out var entry) ? entry : null);

    public Task<bool> TryReserveAsync(string ownerId, string key, string requestHash, CancellationToken cancellationToken) =>
        Task.FromResult(_entries.TryAdd((ownerId, key), new IdempotencyEntry(ownerId, key, requestHash, null, null, null)));

    public Task CompleteAsync(string ownerId, string key, int statusCode, string responseBody, string? location, CancellationToken cancellationToken)
    {
        _entries[(ownerId, key)] = _entries[(ownerId, key)] with { StatusCode = statusCode, ResponseBody = responseBody, Location = location };
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string ownerId, string key, CancellationToken cancellationToken)
    {
        _entries.TryRemove((ownerId, key), out _);
        return Task.CompletedTask;
    }
}

public sealed class RecordingBroker : IEventBroker
{
    public List<OutboxEntry> Sent { get; } = [];

    public Exception? FailWith { get; set; }

    public Task SendAsync(OutboxEntry entry, CancellationToken cancellationToken)
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }

        Sent.Add(entry);
        return Task.CompletedTask;
    }
}
