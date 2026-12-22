using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Domain.UseCases.Accounts;

/// <summary>
/// Reacts to an account event received from the broker (profile consumer): validates it, ignores redeliveries
/// (de-duplication by message id: reserve, project, record as processed) and projects it to the read model.
/// An invalid event raises a
/// <see cref="BusinessException"/> (the consumer dead-letters it, except a <see cref="ConcurrencyException"/>, which it
/// retries); any other failure is transient (the consumer retries).
/// </summary>
public sealed class HandleAccountEventUseCase(IProcessedMessageStore processed, IAccountProjectionStore projection)
{
    private static readonly string[] SupportedTypes = [AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted];

    public async Task<EventHandlingOutcome> ExecuteAsync(IncomingAccountEvent accountEvent, TimeSpan reservationLease, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        Validate(accountEvent);
        var reservation = await processed.TryBeginAsync(accountEvent.MessageId, reservationLease, cancellationToken).ConfigureAwait(false);
        if (reservation != MessageReservation.Reserved)
        {
            return reservation == MessageReservation.AlreadyProcessed ? EventHandlingOutcome.Duplicate : EventHandlingOutcome.InProgress;
        }

        try
        {
            await projection.ProjectAsync(accountEvent, cancellationToken).ConfigureAwait(false);

            // The work is done: a shutdown must not stop the record.
            await processed.CompleteAsync(accountEvent.MessageId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Free it for the redelivery now. If the process dies instead, the lease frees it.
            await processed.ReleaseAsync(accountEvent.MessageId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        AccountMetrics.EventsHandled.Add(1);
        return EventHandlingOutcome.Processed;
    }

    private static void Validate(IncomingAccountEvent accountEvent)
    {
        if (string.IsNullOrWhiteSpace(accountEvent.MessageId))
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "The message id is required");
        }

        if (!SupportedTypes.Contains(accountEvent.EventType))
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"Event type '{accountEvent.EventType}' is not supported");
        }

        if (string.IsNullOrEmpty(accountEvent.SchemaVersion) || !accountEvent.SchemaVersion.StartsWith("1.", StringComparison.Ordinal))
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"Schema version '{accountEvent.SchemaVersion}' is not supported");
        }

        _ = AccountId.Of(accountEvent.AccountId);
    }
}
