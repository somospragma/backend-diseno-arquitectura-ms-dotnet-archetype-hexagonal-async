using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Azure.Cosmos;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>
/// <see cref="IAccountDocumentStore"/> on a Cosmos container. Maps the SDK failures to domain exceptions:
/// 409 and 412 are concurrency conflicts, everything else is a technical failure (database unavailable).
/// </summary>
[ExcludeFromCodeCoverage(Justification = "Thin Cosmos SDK wiring; the repository logic and the SQL builder are tested with fakes.")]
internal sealed class CosmosAccountDocumentStore(Container container) : IAccountDocumentStore
{
    public async Task<AccountDocument?> ReadAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var response = await container.ReadItemAsync<AccountDocument>(id, new PartitionKey(id), cancellationToken: cancellationToken).ConfigureAwait(false);
            response.Resource.ETag = response.ETag;
            return response.Resource;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task CreateAsync(AccountDocument document, CancellationToken cancellationToken)
    {
        try
        {
            await container.CreateItemAsync(document, new PartitionKey(document.Id), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new DocumentConflictException();
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken)
    {
        try
        {
            await container.ReplaceItemAsync(
                document, document.Id, new PartitionKey(document.Id), new ItemRequestOptions { IfMatchEtag = etag }, cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            throw new DocumentConflictException();
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task<IReadOnlyList<AccountDocument>> QueryAsync(AccountQuery query, CancellationToken cancellationToken)
    {
        var (sql, parameters) = CosmosQueryBuilder.Build(query);
        var definition = new QueryDefinition(sql);
        foreach (var (name, value) in parameters)
        {
            definition = definition.WithParameter(name, value);
        }

        var documents = new List<AccountDocument>();
        try
        {
            using var iterator = container.GetItemQueryIterator<AccountDocument>(definition, requestOptions: new QueryRequestOptions { MaxItemCount = query.Limit });
            while (iterator.HasMoreResults && documents.Count < query.Limit)
            {
                var page = await iterator.ReadNextAsync(cancellationToken).ConfigureAwait(false);
                documents.AddRange(page.Resource);
            }
        }
        catch (CosmosException ex)
        {
            throw Unavailable(ex);
        }

        return documents.Take(query.Limit).ToList();
    }

    private static TechnicalException Unavailable(CosmosException ex) =>
        new(ErrorCatalog.DatabaseUnavailable, "Cosmos DB is unavailable", ex);
}
