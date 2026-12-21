using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// Persistent Idempotency-Key store. The composite primary key (owner, key) is the unique constraint
/// that makes two concurrent first requests race on the INSERT: exactly one wins the reservation.
/// </summary>
internal sealed class EfIdempotencyStore(AccountsDbContext db, IOptions<PersistenceOptions> options, TimeProvider clock) : IIdempotencyStore
{
    public Task<IdempotencyEntry?> FindAsync(string ownerId, string key, CancellationToken cancellationToken) =>
        DbGuard.RunAsync(async () =>
        {
            var cutoff = Cutoff();
            var row = await db.IdempotencyKeys.AsNoTracking()
                .FirstOrDefaultAsync(k => k.OwnerId == ownerId && k.Key == key && k.CreatedAt > cutoff, cancellationToken)
                .ConfigureAwait(false);
            return row is null ? null : new IdempotencyEntry(row.OwnerId, row.Key, row.RequestHash, row.StatusCode, row.ResponseBody, row.Location);
        });

    public Task<bool> TryReserveAsync(string ownerId, string key, string requestHash, CancellationToken cancellationToken) =>
        DbGuard.RunAsync(async () =>
        {
            var cutoff = Cutoff();

            // An expired reservation is garbage: remove it so the key can be reused.
            await db.IdempotencyKeys.Where(k => k.OwnerId == ownerId && k.Key == key && k.CreatedAt <= cutoff)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            var reservation = new IdempotencyKeyEntity
            {
                OwnerId = ownerId,
                Key = key,
                RequestHash = requestHash,
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            };
            db.IdempotencyKeys.Add(reservation);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                // The row is changed with set-based commands afterwards: do not keep a stale tracked copy.
                db.Entry(reservation).State = EntityState.Detached;
                return true;
            }
            catch (DbUpdateException)
            {
                // Lost the race (or any other insert failure): only a visible existing row means "already reserved".
                db.ChangeTracker.Clear();
                var exists = await db.IdempotencyKeys.AsNoTracking()
                    .AnyAsync(k => k.OwnerId == ownerId && k.Key == key, cancellationToken).ConfigureAwait(false);
                return exists ? false : throw new InvalidOperationException("Idempotency reservation failed for a reason other than a duplicate key");
            }
        });

    public Task CompleteAsync(string ownerId, string key, int statusCode, string responseBody, string? location, CancellationToken cancellationToken) =>
        DbGuard.RunVoidAsync(() => db.IdempotencyKeys.Where(k => k.OwnerId == ownerId && k.Key == key).ExecuteUpdateAsync(
            set => set
                .SetProperty(k => k.StatusCode, statusCode)
                .SetProperty(k => k.ResponseBody, responseBody)
                .SetProperty(k => k.Location, location),
            cancellationToken));

    public Task ReleaseAsync(string ownerId, string key, CancellationToken cancellationToken) =>
        DbGuard.RunVoidAsync(() => db.IdempotencyKeys.Where(k => k.OwnerId == ownerId && k.Key == key)
            .ExecuteDeleteAsync(cancellationToken));

    private DateTime Cutoff() => (clock.GetUtcNow() - options.Value.IdempotencyTtl).UtcDateTime;
}
