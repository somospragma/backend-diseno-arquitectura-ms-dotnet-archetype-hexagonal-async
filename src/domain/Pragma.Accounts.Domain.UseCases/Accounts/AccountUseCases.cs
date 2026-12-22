using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Domain.UseCases.Accounts;

/// <summary>Opens an account owned by the caller and records the events of the aggregate (ACCOUNT_CREATED) in the same transaction.</summary>
public sealed class CreateAccountUseCase(IAccountRepository accounts, IEventPublisher events, IUnitOfWork unitOfWork, TimeProvider clock)
{
    public async Task<Versioned<Account>> ExecuteAsync(NewAccount data, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(caller);
        var account = Account.Open(AccountId.New(clock), data, caller.Id, clock.GetUtcNow());
        var saved = await AccountWrites.SaveAndPublishAsync(
            account, token => accounts.AddAsync(account, token), events, unitOfWork, cancellationToken).ConfigureAwait(false);
        AccountMetrics.Created.Add(1);
        return saved;
    }
}

/// <summary>Reads one account (cache-aside) enforcing object-level authorization.</summary>
public sealed class GetAccountUseCase(IAccountRepository accounts, ICacheGateway cache)
{
    public async Task<Versioned<Account>> ExecuteAsync(string id, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var account = await cache.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            account = await accounts.FindByIdAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new AccountNotFoundException(id);
            await cache.SetAsync(account, cancellationToken).ConfigureAwait(false);
        }

        account.Value.EnsureAccessibleBy(caller);
        return account;
    }
}

/// <summary>Lists accounts with keyset pagination. Non-administrators only see their own accounts.</summary>
public sealed class ListAccountsUseCase(IAccountRepository accounts)
{
    public const int MaxPageSize = 100;

    public Task<Page<Account>> ExecuteAsync(Caller caller, string? afterId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var criteria = new AccountSearchCriteria(OwnerId: caller.IsAdmin ? null : caller.Id);
        return accounts.SearchAsync(criteria, afterId, Math.Clamp(limit, 1, MaxPageSize), cancellationToken);
    }
}

/// <summary>Search by criteria (HTTP QUERY). Non-administrators are always restricted to their own accounts.</summary>
public sealed class SearchAccountsUseCase(IAccountRepository accounts)
{
    public Task<Page<Account>> ExecuteAsync(
        AccountSearchCriteria criteria, Caller caller, string? afterId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(caller);
        var scoped = criteria with { OwnerId = caller.IsAdmin ? criteria.OwnerId : caller.Id };
        return accounts.SearchAsync(scoped, afterId, Math.Clamp(limit, 1, ListAccountsUseCase.MaxPageSize), cancellationToken);
    }
}

/// <summary>Full replacement (HTTP PUT) guarded by the If-Match revision.</summary>
public sealed class UpdateAccountUseCase(
    IAccountRepository accounts, ICacheGateway cache, IEventPublisher events, IUnitOfWork unitOfWork, TimeProvider clock)
{
    public async Task<Versioned<Account>> ExecuteAsync(
        string id, AccountChanges changes, Revision expected, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(caller);
        var current = await AccountWrites.LoadForWriteAsync(accounts, id, caller, expected, cancellationToken).ConfigureAwait(false);
        current.Value.Replace(changes, clock.GetUtcNow());
        return await AccountWrites.SaveAndNotifyAsync(current, accounts, cache, events, unitOfWork, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Partial update (HTTP PATCH) guarded by the If-Match revision.</summary>
public sealed class PatchAccountUseCase(
    IAccountRepository accounts, ICacheGateway cache, IEventPublisher events, IUnitOfWork unitOfWork, TimeProvider clock)
{
    public async Task<Versioned<Account>> ExecuteAsync(
        string id, AccountPatch patch, Revision expected, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(caller);
        var current = await AccountWrites.LoadForWriteAsync(accounts, id, caller, expected, cancellationToken).ConfigureAwait(false);
        current.Value.Apply(patch, clock.GetUtcNow());
        return await AccountWrites.SaveAndNotifyAsync(current, accounts, cache, events, unitOfWork, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Soft deletes an account (administrators only) and records ACCOUNT_DELETED in the same transaction.</summary>
public sealed class DeleteAccountUseCase(
    IAccountRepository accounts, ICacheGateway cache, IEventPublisher events, IUnitOfWork unitOfWork, TimeProvider clock)
{
    public async Task ExecuteAsync(string id, Revision? expected, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!caller.IsAdmin)
        {
            throw new ForbiddenException("Only administrators can delete accounts");
        }

        var current = await accounts.FindByIdAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountNotFoundException(id);
        if (expected is { } revision)
        {
            AccountWrites.EnsureRevision(current, revision);
        }

        var account = current.Value;
        account.Delete(clock.GetUtcNow());
        await AccountWrites.SaveAndPublishAsync(
            account, token => accounts.UpdateAsync(account, current.Revision, token), events, unitOfWork, cancellationToken).ConfigureAwait(false);
        await cache.EvictAsync(id, cancellationToken).ConfigureAwait(false);
        AccountMetrics.Deleted.Add(1);
    }
}

/// <summary>Credit score of an account the caller may access.</summary>
public sealed class GetCreditScoreUseCase(IAccountRepository accounts, ICreditScoreGateway creditScores)
{
    public async Task<CreditScore> ExecuteAsync(string accountId, Caller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var account = await accounts.FindByIdAsync(accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountNotFoundException(accountId);
        account.Value.EnsureAccessibleBy(caller);
        return await creditScores.GetAsync(accountId, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Sends due outbox entries to the broker with exponential backoff. After
/// <see cref="OutboxPolicy.MaxAttempts"/> failures an entry is dead-lettered for manual replay.
/// </summary>
public sealed class DispatchOutboxUseCase(IOutboxStore store, IEventBroker broker, TimeProvider clock, OutboxPolicy policy)
{
    private const int MaxErrorLength = 500;

    public async Task<OutboxDispatchResult> ExecuteAsync(CancellationToken cancellationToken)
    {
        var due = await store.FetchDueAsync(policy.BatchSize, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        int sent = 0, retried = 0, deadLettered = 0;
        foreach (var entry in due)
        {
            try
            {
                await broker.SendAsync(entry, cancellationToken).ConfigureAwait(false);
                await store.MarkSentAsync(entry.Id, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                sent++;
                AccountMetrics.OutboxSent.Add(1);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var attempts = entry.Attempts + 1;
                var error = Describe(ex);
                if (attempts >= policy.MaxAttempts)
                {
                    await store.MarkDeadLetteredAsync(entry.Id, attempts, error, cancellationToken).ConfigureAwait(false);
                    deadLettered++;
                    AccountMetrics.OutboxDeadLettered.Add(1);
                }
                else
                {
                    var next = clock.GetUtcNow() + BackoffFor(attempts);
                    await store.MarkRetryAsync(entry.Id, attempts, next, error, cancellationToken).ConfigureAwait(false);
                    retried++;
                    AccountMetrics.OutboxRetried.Add(1);
                }
            }
        }

        return new OutboxDispatchResult(sent, retried, deadLettered);
    }

    /// <summary>BaseDelay * 2^(attempts - 1), capped at MaxDelay.</summary>
    internal TimeSpan BackoffFor(int attempts)
    {
        var factor = 1L << Math.Min(attempts - 1, 20);
        return TimeSpan.FromTicks(Math.Min(policy.MaxDelay.Ticks, policy.BaseDelay.Ticks * factor));
    }

    private static string Describe(Exception ex)
    {
        var text = $"{ex.GetType().Name}: {ex.Message}";
        return text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];
    }
}

internal static class AccountWrites
{
    public static async Task<Versioned<Account>> LoadForWriteAsync(
        IAccountRepository accounts, string id, Caller caller, Revision expected, CancellationToken cancellationToken)
    {
        var current = await accounts.FindByIdAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountNotFoundException(id);
        current.Value.EnsureAccessibleBy(caller);
        EnsureRevision(current, expected);
        return current;
    }

    /// <summary>Optimistic concurrency: the revision the caller saw must be the current one.</summary>
    public static void EnsureRevision(Versioned<Account> current, Revision expected)
    {
        if (current.Revision != expected)
        {
            throw new ConcurrencyException();
        }
    }

    /// <summary>
    /// Saves the aggregate and records its pending domain events in one unit of work. The events are read
    /// without clearing them inside the transaction (a retrying execution strategy replays the action) and are
    /// dequeued only after the unit of work committed.
    /// </summary>
    public static async Task<Versioned<Account>> SaveAndPublishAsync(
        Account account,
        Func<CancellationToken, Task<Versioned<Account>>> save,
        IEventPublisher events,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        var saved = await unitOfWork.ExecuteAsync(
            async token =>
            {
                var stored = await save(token).ConfigureAwait(false);
                foreach (var domainEvent in account.DomainEvents)
                {
                    await events.PublishAsync(domainEvent, token).ConfigureAwait(false);
                }
                return stored;
            },
            cancellationToken).ConfigureAwait(false);
        _ = account.DequeueEvents();
        return saved;
    }
    public static async Task<Versioned<Account>> SaveAndNotifyAsync(
        Versioned<Account> current,
        IAccountRepository accounts,
        ICacheGateway cache,
        IEventPublisher events,
        IUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        var account = current.Value;
        var saved = await SaveAndPublishAsync(
            account, token => accounts.UpdateAsync(account, current.Revision, token), events, unitOfWork, cancellationToken).ConfigureAwait(false);
        await cache.EvictAsync(account.Id.Value, cancellationToken).ConfigureAwait(false);
        AccountMetrics.Updated.Add(1);
        return saved;
    }
}
