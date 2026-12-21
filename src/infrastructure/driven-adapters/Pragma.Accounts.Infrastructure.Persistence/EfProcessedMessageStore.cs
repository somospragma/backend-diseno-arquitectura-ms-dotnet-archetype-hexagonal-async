using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// De-duplication of consumed broker messages (profile consumer). It reuses the idempotency table, so no
/// schema change is needed: the owner is the fixed consumer name and the key is the broker message id.
/// </summary>
internal sealed class EfProcessedMessageStore(IIdempotencyStore store) : IProcessedMessageStore
{
    internal const string Owner = "consumer";
    private const string RequestHash = "processed";

    public Task<bool> TryMarkProcessedAsync(string messageId, CancellationToken cancellationToken) =>
        store.TryReserveAsync(Owner, messageId, RequestHash, cancellationToken);

    public Task UnmarkAsync(string messageId, CancellationToken cancellationToken) =>
        store.ReleaseAsync(Owner, messageId, cancellationToken);
}
