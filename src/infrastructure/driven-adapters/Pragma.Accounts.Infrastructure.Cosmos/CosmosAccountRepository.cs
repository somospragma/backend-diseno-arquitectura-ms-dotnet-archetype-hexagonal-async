using System.Globalization;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>A page request against the document store: keyset by id, already scoped by the criteria.</summary>
/// <param name="Criteria">Filters. Soft deleted documents are always excluded.</param>
/// <param name="AfterId">Return only documents whose id is greater than this one.</param>
/// <param name="Limit">Maximum number of documents to return.</param>
internal sealed record AccountQuery(AccountSearchCriteria Criteria, string? AfterId, int Limit);

/// <summary>The write lost an optimistic concurrency race (HTTP 409 or 412 from Cosmos).</summary>
internal sealed class DocumentConflictException() : Exception("The document was created or changed by someone else");

/// <summary>Document operations the repository needs. A thin seam over the Cosmos container, so the repository is tested with a fake.</summary>
internal interface IAccountDocumentStore
{
    /// <summary>Reads by id (including soft deleted documents). Returns null when it does not exist. The ETag is filled.</summary>
    Task<AccountDocument?> ReadAsync(string id, CancellationToken cancellationToken);

    /// <summary>Creates the document. Throws <see cref="DocumentConflictException"/> if the id already exists.</summary>
    Task CreateAsync(AccountDocument document, CancellationToken cancellationToken);

    /// <summary>Replaces the document only if its ETag is still the given one. Throws <see cref="DocumentConflictException"/> otherwise.</summary>
    Task ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken);

    /// <summary>Live (not soft deleted) documents ordered by id.</summary>
    Task<IReadOnlyList<AccountDocument>> QueryAsync(AccountQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// IAccountRepository on Azure Cosmos DB. Optimistic concurrency: the expected revision must match the stored
/// version and the replace carries the document ETag (IfMatchEtag). Soft deleted documents are never returned.
/// Pagination is keyset by id, so the REST cursor is the same as with PostgreSQL.
/// </summary>
internal sealed class CosmosAccountRepository(IAccountDocumentStore store) : IAccountRepository
{
    public async Task<Versioned<Account>> AddAsync(Account account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var created = AccountDocumentMapper.From(account, version: 1);
        try
        {
            await store.CreateAsync(created, cancellationToken).ConfigureAwait(false);
        }
        catch (DocumentConflictException)
        {
            throw new ConcurrencyException();
        }

        return AccountDocumentMapper.ToVersioned(created);
    }

    public async Task<Versioned<Account>> UpdateAsync(Account account, Revision expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var existing = await store.ReadAsync(account.Id.Value, cancellationToken).ConfigureAwait(false);
        if (existing is null || AccountDocumentMapper.ToRevision(existing.Version) != expected || string.IsNullOrEmpty(existing.ETag))
        {
            throw new ConcurrencyException();
        }

        var updated = AccountDocumentMapper.From(account, existing.Version + 1);
        try
        {
            await store.ReplaceAsync(updated, existing.ETag, cancellationToken).ConfigureAwait(false);
        }
        catch (DocumentConflictException)
        {
            throw new ConcurrencyException();
        }

        return AccountDocumentMapper.ToVersioned(updated);
    }

    public async Task<Versioned<Account>?> FindByIdAsync(string id, CancellationToken cancellationToken)
    {
        var document = await store.ReadAsync(id, cancellationToken).ConfigureAwait(false);
        return document is null || document.DeletedAt is not null ? null : AccountDocumentMapper.ToVersioned(document);
    }

    public async Task<bool> ExistsByIdAsync(string id, CancellationToken cancellationToken) =>
        await FindByIdAsync(id, cancellationToken).ConfigureAwait(false) is not null;

    public async Task<Page<Account>> SearchAsync(AccountSearchCriteria criteria, string? afterId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        // One extra document tells whether another page exists.
        var documents = await store.QueryAsync(new AccountQuery(criteria, afterId, limit + 1), cancellationToken).ConfigureAwait(false);
        var items = documents.Take(limit).Select(AccountDocumentMapper.ToDomain).ToList();
        return new Page<Account>(items, documents.Count > limit ? items[^1].Id.Value : null);
    }
}

internal static class AccountDocumentMapper
{
    public static Account ToDomain(AccountDocument document) => Account.Restore(
        document.Id,
        document.HolderName,
        document.Email,
        document.AccountType,
        document.Balance,
        document.Status,
        document.CreatedAt,
        document.OwnerId,
        document.DeletedAt);

    public static Versioned<Account> ToVersioned(AccountDocument document) => new(ToDomain(document), ToRevision(document.Version));

    /// <summary>The revision issued by this adapter is the version stored in the document.</summary>
    public static Revision ToRevision(long version) => new(version.ToString(CultureInfo.InvariantCulture));

    /// <summary>Copies the aggregate state. The version is managed by the repository.</summary>
    public static AccountDocument From(Account account, long version) => new()
    {
        Id = account.Id.Value,
        HolderName = account.HolderName,
        Email = account.Email.Value,
        AccountType = account.AccountType,
        Balance = account.Balance.Amount,
        Status = account.Status.ToCode(),
        CreatedAt = account.CreatedAt,
        OwnerId = account.OwnerId,
        DeletedAt = account.DeletedAt,
        Version = version,
    };
}
