using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

/// <summary>
/// Bank account: the aggregate root. State changes only happen through its methods, so an
/// instance can never hold an invalid combination of values (no public setters). Every business
/// method records the matching domain event (<see cref="AccountOpened"/>, <see cref="AccountUpdated"/>,
/// <see cref="AccountDeleted"/>); <see cref="Restore"/> never records events.
/// </summary>
public sealed class Account : AggregateRoot<AccountId>
{
    public const int MaxHolderNameLength = 120;
    public const int MaxAccountTypeLength = 30;

    private Account(
        AccountId id,
        string holderName,
        EmailAddress email,
        string accountType,
        Money balance,
        AccountStatus status,
        DateTimeOffset createdAt,
        string ownerId,
        DateTimeOffset? deletedAt,
        long version)
        : base(id)
    {
        HolderName = holderName;
        Email = email;
        AccountType = accountType;
        Balance = balance;
        Status = status;
        CreatedAt = createdAt;
        OwnerId = ownerId;
        DeletedAt = deletedAt;
        Version = version;
    }


    public string HolderName { get; private set; }

    /// <summary>Personal data (PII): masked in responses and logs.</summary>
    public EmailAddress Email { get; private set; }

    public string AccountType { get; private set; }

    public Money Balance { get; private set; }

    public AccountStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>Object id (oid claim) of the identity that created the account.</summary>
    public string OwnerId { get; }

    /// <summary>Soft delete marker. A deleted account is invisible to every query.</summary>
    public DateTimeOffset? DeletedAt { get; private set; }

    /// <summary>Optimistic concurrency token, maintained by the persistence adapter. Exposed as ETag.</summary>
    public long Version { get; }

    /// <summary>Opens a new active account.</summary>
    public static Account Open(AccountId id, NewAccount data, string ownerId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        var account = new Account(
            id,
            RequiredText(data.HolderName, "Holder name", MaxHolderNameLength),
            EmailAddress.Of(data.Email),
            RequiredText(data.AccountType, "Account type", MaxAccountTypeLength),
            Money.Of(data.Balance),
            AccountStatus.Active,
            now,
            ownerId,
            null,
            0);
        account.Raise(new AccountOpened(DomainEvent.NewEventId(now), id.Value, now));
        return account;
    }

    /// <summary>Rebuilds an account from storage without applying creation rules.</summary>
    public static Account Restore(
        string id,
        string holderName,
        string email,
        string accountType,
        decimal balance,
        string status,
        DateTimeOffset createdAt,
        string ownerId,
        DateTimeOffset? deletedAt,
        long version)
    {
        if (!AccountStatusCodes.TryParse(status, out var parsed))
        {
            throw new BusinessException(ErrorCatalog.AccountInvalidState, $"Stored status '{status}' is not valid");
        }

        return new Account(
            AccountId.Of(id), holderName, EmailAddress.Of(email), accountType, Money.Of(balance), parsed, createdAt, ownerId, deletedAt, version);
    }

    /// <summary>Full replacement of the mutable fields (HTTP PUT). Identity and creation date are kept.</summary>
    public void Replace(AccountChanges changes, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var status = ParseStatus(changes.Status);
        HolderName = RequiredText(changes.HolderName, "Holder name", MaxHolderNameLength);
        Email = EmailAddress.Of(changes.Email);
        AccountType = RequiredText(changes.AccountType, "Account type", MaxAccountTypeLength);
        Balance = Money.Of(changes.Balance);
        Status = status;
        Raise(new AccountUpdated(DomainEvent.NewEventId(now), Id.Value, now));
    }

    /// <summary>Applies only the fields present in the patch (HTTP PATCH).</summary>
    public void Apply(AccountPatch patch, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var status = string.IsNullOrWhiteSpace(patch.Status) ? Status : ParseStatus(patch.Status);
        var holder = string.IsNullOrWhiteSpace(patch.HolderName)
            ? HolderName
            : RequiredText(patch.HolderName, "Holder name", MaxHolderNameLength);
        var email = string.IsNullOrWhiteSpace(patch.Email) ? Email : EmailAddress.Of(patch.Email);
        var type = string.IsNullOrWhiteSpace(patch.AccountType)
            ? AccountType
            : RequiredText(patch.AccountType, "Account type", MaxAccountTypeLength);
        var balance = patch.Balance is { } amount ? Money.Of(amount) : Balance;

        HolderName = holder;
        Email = email;
        AccountType = type;
        Balance = balance;
        Status = status;
        Raise(new AccountUpdated(DomainEvent.NewEventId(now), Id.Value, now));
    }

    /// <summary>Marks the account as deleted (soft delete).</summary>
    public void Delete(DateTimeOffset now)
    {
        if (DeletedAt is not null)
        {
            throw new AccountNotFoundException(Id.Value);
        }

        DeletedAt = now;
        Raise(new AccountDeleted(DomainEvent.NewEventId(now), Id.Value, now));
    }

    /// <summary>Object-level authorization: only the owner or an administrator may touch the account.</summary>
    public void EnsureAccessibleBy(Caller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (!caller.IsAdmin && !string.Equals(caller.Id, OwnerId, StringComparison.Ordinal))
        {
            throw new ForbiddenException();
        }
    }

    /// <summary>Optimistic concurrency: the version the caller saw must be the current one.</summary>
    public void EnsureVersion(long expectedVersion)
    {
        if (expectedVersion != Version)
        {
            throw new ConcurrencyException();
        }
    }

    private static AccountStatus ParseStatus(string? code) =>
        AccountStatusCodes.TryParse(code, out var status)
            ? status
            : throw new BusinessException(ErrorCatalog.AccountInvalidState, $"Status '{code}' is not valid");

    private static string RequiredText(string? value, string field, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maxLength)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"{field} must be 1 to {maxLength} characters");
        }

        return trimmed;
    }
}
