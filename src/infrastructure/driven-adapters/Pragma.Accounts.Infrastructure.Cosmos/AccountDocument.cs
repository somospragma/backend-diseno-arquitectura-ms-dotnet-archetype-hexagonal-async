using System.Text.Json.Serialization;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>
/// Cosmos document of an account (never leaves the adapter). The partition key is /id: every operation of the
/// aggregate is a single-partition point operation. Use /ownerId instead if most reads are "my accounts" queries
/// (documented in docs/profiles.md).
/// </summary>
internal sealed class AccountDocument
{
    public const string PartitionKeyPath = "/id";

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("holderName")]
    public string HolderName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("accountType")]
    public string AccountType { get; set; } = string.Empty;

    [JsonPropertyName("balance")]
    public decimal Balance { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("ownerId")]
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>Soft delete marker. A document with a value here is invisible to every query.</summary>
    [JsonPropertyName("deletedAt")]
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>Aggregate version (the ETag exposed by the REST API).</summary>
    [JsonPropertyName("version")]
    public long Version { get; set; }

    /// <summary>Cosmos concurrency token (_etag), used with IfMatchEtag on every replace.</summary>
    [JsonPropertyName("_etag")]
    public string? ETag { get; set; }
}
