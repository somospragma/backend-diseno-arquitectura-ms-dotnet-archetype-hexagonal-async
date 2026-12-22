using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Repository of the Account aggregate. Deleted (soft deleted) accounts are never returned.</summary>
public interface IAccountRepository
{
    /// <summary>Stores a new account and returns it with its first revision.</summary>
    Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken);

    /// <summary>
    /// Updates a stored account only if it is still at <paramref name="expected"/>. Throws
    /// <see cref="Pragma.Accounts.Domain.Model.Exceptions.ConcurrencyException"/> otherwise.
    /// </summary>
    Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken);

    Task<Versioned<Account>?> FindByIdAsync(string id, CancellationToken cancellationToken);

    Task<bool> ExistsByIdAsync(string id, CancellationToken cancellationToken);

    /// <summary>Keyset-paginated search (HTTP GET list and QUERY). Results are ordered by id.</summary>
    Task<Page<Account>> SearchAsync(AccountSearchCriteria criteria, string? afterId, int limit, CancellationToken cancellationToken);
}
