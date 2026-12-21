namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>Builds the parameterized Cosmos SQL of a page request. Values are never concatenated into the text.</summary>
internal static class CosmosQueryBuilder
{
    public const string LivePredicate = "(NOT IS_DEFINED(c.deletedAt) OR IS_NULL(c.deletedAt))";

    public static (string Sql, IReadOnlyDictionary<string, object> Parameters) Build(AccountQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var clauses = new List<string> { LivePredicate };
        var parameters = new Dictionary<string, object>(StringComparer.Ordinal) { ["@take"] = query.Limit };
        var criteria = query.Criteria;
        if (!string.IsNullOrWhiteSpace(criteria.OwnerId))
        {
            clauses.Add("c.ownerId = @ownerId");
            parameters["@ownerId"] = criteria.OwnerId;
        }

        if (!string.IsNullOrWhiteSpace(criteria.Status))
        {
            clauses.Add("c.status = @status");
            parameters["@status"] = criteria.Status;
        }

        if (!string.IsNullOrWhiteSpace(criteria.AccountType))
        {
            clauses.Add("c.accountType = @accountType");
            parameters["@accountType"] = criteria.AccountType;
        }

        if (!string.IsNullOrWhiteSpace(criteria.HolderName))
        {
            clauses.Add("CONTAINS(c.holderName, @holderName, false)");
            parameters["@holderName"] = criteria.HolderName;
        }

        if (!string.IsNullOrEmpty(query.AfterId))
        {
            clauses.Add("c.id > @afterId");
            parameters["@afterId"] = query.AfterId;
        }

        return ($"SELECT * FROM c WHERE {string.Join(" AND ", clauses)} ORDER BY c.id OFFSET 0 LIMIT @take", parameters);
    }
}
