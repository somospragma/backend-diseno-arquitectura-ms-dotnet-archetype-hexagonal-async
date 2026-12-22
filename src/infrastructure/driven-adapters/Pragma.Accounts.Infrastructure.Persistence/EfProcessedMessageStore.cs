using Microsoft.EntityFrameworkCore;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// De-duplication of consumed broker messages (profile consumer). It reuses the idempotency table, so no
/// schema change is needed: the owner is the fixed consumer name and the key is the broker message id.
/// A row without status code is a reservation that started at CreatedAt; with status code, the message was processed.
/// </summary>
internal sealed class EfProcessedMessageStore(AccountsDbContext db, IIdempotencyStore store, TimeProvider clock) : IProcessedMessageStore
{
    internal const string Owner = "consumer";
    private const string RequestHash = "processed";
    private const int ProcessedStatus = 200;

    public async Task<MessageReservation> TryBeginAsync(string messageId, TimeSpan lease, CancellationToken cancellationToken)
    {
        if (await store.TryReserveAsync(Owner, messageId, RequestHash, cancellationToken).ConfigureAwait(false))
        {
            return MessageReservation.Reserved;
        }

        // Take over an expired reservation. One conditional statement, so only one instance wins.
        var now = clock.GetUtcNow().UtcDateTime;
        var expired = now - lease;
        var taken = await DbGuard.RunAsync(() => Reservation(messageId)
            .Where(k => k.CreatedAt <= expired)
            .ExecuteUpdateAsync(set => set.SetProperty(k => k.CreatedAt, now), cancellationToken)).ConfigureAwait(false);
        if (taken == 1)
        {
            return MessageReservation.Reserved;
        }

        // A row released in the meantime is also "in progress": the redelivery reserves it.
        var entry = await store.FindAsync(Owner, messageId, cancellationToken).ConfigureAwait(false);
        return entry?.StatusCode is null ? MessageReservation.InProgress : MessageReservation.AlreadyProcessed;
    }

    public Task CompleteAsync(string messageId, CancellationToken cancellationToken) =>
        store.CompleteAsync(Owner, messageId, ProcessedStatus, string.Empty, null, cancellationToken);

    public Task ReleaseAsync(string messageId, CancellationToken cancellationToken) =>
        DbGuard.RunVoidAsync(() => Reservation(messageId).ExecuteDeleteAsync(cancellationToken));

    private IQueryable<IdempotencyKeyEntity> Reservation(string messageId) =>
        db.IdempotencyKeys.Where(k => k.OwnerId == Owner && k.Key == messageId && k.StatusCode == null);
}
