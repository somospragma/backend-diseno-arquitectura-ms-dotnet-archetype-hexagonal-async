using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// Wire contract of the published event (docs/schemas/account-event.v1.schema.json, schema version 1). The domain
/// event is mapped to it in this adapter, so the message contract does not depend on the domain model.
/// </summary>
/// <param name="AccountId">Affected account.</param>
/// <param name="EventId">Unique event id (UUID v7), also used as broker message id for de-duplication.</param>
/// <param name="Type">One of ACCOUNT_CREATED, ACCOUNT_UPDATED, ACCOUNT_DELETED.</param>
/// <param name="OccurredAt">Event time (UTC).</param>
/// <param name="SchemaVersion">Version of the event contract. Bumped on breaking changes.</param>
internal sealed record AccountEvent(string AccountId, string EventId, string Type, DateTimeOffset OccurredAt, string SchemaVersion = AccountEvent.CurrentSchemaVersion)
{
    public const string CurrentSchemaVersion = DomainEvent.CurrentSchemaVersion;
}

/// <summary>Maps a domain event to the published message.</summary>
internal static class AccountEventMapper
{
    public static AccountEvent ToMessage(IDomainEvent domainEvent) =>
        new(domainEvent.AggregateId, domainEvent.EventId, domainEvent.Type, domainEvent.OccurredAt, domainEvent.SchemaVersion);
}

/// <summary>
/// IEventPublisher implemented as a transactional outbox: the event is inserted through the same
/// DbContext (and therefore the same transaction) as the aggregate. Delivery to the broker is done
/// later by the outbox dispatcher, so a broker outage can never lose an event nor leave the
/// database inconsistent with what was announced.
/// </summary>
internal sealed class OutboxEventPublisher(AccountsDbContext db) : IEventPublisher
{
    /// <summary>Correlation id travels as Activity baggage (set by the correlation middleware).</summary>
    public const string CorrelationBaggageKey = "correlationId";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        return DbGuard.RunVoidAsync(async () =>
        {
            var accountEvent = AccountEventMapper.ToMessage(domainEvent);
            var occurred = accountEvent.OccurredAt.UtcDateTime;
            db.OutboxMessages.Add(new OutboxMessageEntity
            {
                Id = accountEvent.EventId,
                EventType = accountEvent.Type,
                Payload = JsonSerializer.Serialize(accountEvent, Json),
                CorrelationId = Activity.Current?.GetBaggageItem(CorrelationBaggageKey),
                OccurredAt = occurred,
                Status = OutboxStatus.Pending,
                NextAttemptAt = occurred,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        });
    }
}

/// <summary>Outbox read/update side used by the dispatcher.</summary>
internal sealed class EfOutboxStore(AccountsDbContext db) : IOutboxStore
{
    public Task<IReadOnlyList<OutboxEntry>> FetchDueAsync(int batchSize, DateTimeOffset now, CancellationToken cancellationToken) =>
        DbGuard.RunAsync<IReadOnlyList<OutboxEntry>>(async () =>
        {
            var utc = now.UtcDateTime;
            var rows = await db.OutboxMessages.AsNoTracking()
                .Where(m => m.Status == OutboxStatus.Pending && m.NextAttemptAt <= utc)
                .OrderBy(m => m.NextAttemptAt).ThenBy(m => m.OccurredAt)
                .Take(batchSize)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return rows.ConvertAll(Map);
        });

    public Task MarkSentAsync(string id, DateTimeOffset now, CancellationToken cancellationToken) =>
        DbGuard.RunVoidAsync(() => db.OutboxMessages.Where(m => m.Id == id).ExecuteUpdateAsync(
            set => set
                .SetProperty(m => m.Status, OutboxStatus.Sent)
                .SetProperty(m => m.ProcessedAt, now.UtcDateTime)
                .SetProperty(m => m.LastError, (string?)null),
            cancellationToken));

    public Task MarkRetryAsync(string id, int attempts, DateTimeOffset nextAttemptAt, string error, CancellationToken cancellationToken) =>
        DbGuard.RunVoidAsync(() => db.OutboxMessages.Where(m => m.Id == id).ExecuteUpdateAsync(
            set => set
                .SetProperty(m => m.Attempts, attempts)
                .SetProperty(m => m.NextAttemptAt, nextAttemptAt.UtcDateTime)
                .SetProperty(m => m.LastError, error),
            cancellationToken));

    public Task MarkDeadLetteredAsync(string id, int attempts, string error, CancellationToken cancellationToken) =>
        DbGuard.RunVoidAsync(() => db.OutboxMessages.Where(m => m.Id == id).ExecuteUpdateAsync(
            set => set
                .SetProperty(m => m.Status, OutboxStatus.DeadLettered)
                .SetProperty(m => m.Attempts, attempts)
                .SetProperty(m => m.LastError, error),
            cancellationToken));

    private static OutboxEntry Map(OutboxMessageEntity row) => new(
        row.Id,
        row.EventType,
        row.Payload,
        row.CorrelationId,
        new DateTimeOffset(DateTime.SpecifyKind(row.OccurredAt, DateTimeKind.Utc)),
        row.Attempts);
}
