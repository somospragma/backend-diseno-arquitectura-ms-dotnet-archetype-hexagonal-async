using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>IAccountRepository on EF Core. Reads are untracked; writes use the version column for optimistic concurrency.</summary>
internal sealed class EfAccountRepository(AccountsDbContext db) : IAccountRepository
{
    public Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return DbGuard.RunAsync(async () =>
        {
            var entity = new AccountEntity { Id = account.Id.Value, Version = 1 };
            db.Accounts.Add(entity);
            AccountMapper.CopyTo(account, entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AccountMapper.ToVersioned(entity);
        });
    }

    public Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var version = AccountMapper.ToVersion(expected);
        return DbGuard.RunAsync(async () =>
        {
            // IgnoreQueryFilters: a soft delete is itself an update of the row.
            var entity = await db.Accounts.IgnoreQueryFilters()
                .FirstOrDefaultAsync(a => a.Id == account.Id.Value, cancellationToken).ConfigureAwait(false)
                ?? throw new ConcurrencyException();

            // UPDATE ... WHERE version = <version the caller loaded>; zero rows means somebody else won.
            db.Entry(entity).Property(a => a.Version).OriginalValue = version;
            entity.Version = version + 1;
            AccountMapper.CopyTo(account, entity);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return AccountMapper.ToVersioned(entity);
        });
    }

    public Task<Versioned<Account>?> FindByIdAsync(string id, CancellationToken cancellationToken) =>
        DbGuard.RunAsync(async () =>
        {
            var entity = await db.Accounts.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
            return entity is null ? null : AccountMapper.ToVersioned(entity);
        });

    public Task<bool> ExistsByIdAsync(string id, CancellationToken cancellationToken) =>
        DbGuard.RunAsync(() => db.Accounts.AsNoTracking().AnyAsync(a => a.Id == id, cancellationToken));

    public Task<Page<Account>> SearchAsync(AccountSearchCriteria criteria, string? afterId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        return DbGuard.RunAsync(async () =>
        {
            var query = db.Accounts.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(criteria.OwnerId))
            {
                query = query.Where(a => a.OwnerId == criteria.OwnerId);
            }

            if (!string.IsNullOrWhiteSpace(criteria.Status))
            {
                query = query.Where(a => a.Status == criteria.Status);
            }

            if (!string.IsNullOrWhiteSpace(criteria.AccountType))
            {
                query = query.Where(a => a.AccountType == criteria.AccountType);
            }

            if (!string.IsNullOrWhiteSpace(criteria.HolderName))
            {
                var pattern = $"%{EscapeLike(criteria.HolderName)}%";
                query = query.Where(a => EF.Functions.Like(a.HolderName, pattern, "\\"));
            }

            if (!string.IsNullOrEmpty(afterId))
            {
                query = query.Where(a => a.Id.CompareTo(afterId) > 0);
            }

            // Keyset pagination: ordered by the primary key and one extra row to know whether another page exists.
            var entities = await query.OrderBy(a => a.Id).Take(limit + 1)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var hasMore = entities.Count > limit;
            var items = entities.Take(limit).Select(AccountMapper.ToDomain).ToList();
            return new Page<Account>(items, hasMore ? items[^1].Id.Value : null);
        });
    }

    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}

internal static class AccountMapper
{
    public static Account ToDomain(AccountEntity entity) => Account.Restore(
        entity.Id,
        entity.HolderName,
        entity.Email,
        entity.AccountType,
        entity.Balance,
        entity.Status,
        entity.CreatedAt,
        entity.OwnerId,
        entity.DeletedAt);

    public static Versioned<Account> ToVersioned(AccountEntity entity) =>
        new(ToDomain(entity), new Revision(entity.Version.ToString(CultureInfo.InvariantCulture)));

    /// <summary>The revision issued by this adapter is the version column. Anything else cannot match a row.</summary>
    public static long ToVersion(Revision revision) =>
        long.TryParse(revision.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : throw new ConcurrencyException();

    /// <summary>Copies the domain state to the entity. The version is managed by the gateway.</summary>
    public static void CopyTo(Account account, AccountEntity entity)
    {
        entity.HolderName = account.HolderName;
        entity.Email = account.Email.Value;
        entity.AccountType = account.AccountType;
        entity.Balance = account.Balance.Amount;
        entity.Status = account.Status.ToCode();
        entity.CreatedAt = account.CreatedAt;
        entity.OwnerId = account.OwnerId;
        entity.DeletedAt = account.DeletedAt;
    }
}
