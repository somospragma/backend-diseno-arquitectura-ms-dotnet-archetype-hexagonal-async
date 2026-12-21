using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Repository of the Account aggregate. Deleted (soft deleted) accounts are never returned.</summary>
public interface IAccountRepository
{
    /// <summary>Inserts or updates. Throws <see cref="Pragma.Accounts.Domain.Model.Exceptions.ConcurrencyException"/> if the stored version changed.</summary>
    Task<Account> SaveAsync(Account account, CancellationToken cancellationToken);

    Task<Account?> FindByIdAsync(string id, CancellationToken cancellationToken);

    Task<bool> ExistsByIdAsync(string id, CancellationToken cancellationToken);

    /// <summary>Keyset-paginated search (HTTP GET list and QUERY). Results are ordered by id.</summary>
    Task<Page<Account>> SearchAsync(AccountSearchCriteria criteria, string? afterId, int limit, CancellationToken cancellationToken);
}
