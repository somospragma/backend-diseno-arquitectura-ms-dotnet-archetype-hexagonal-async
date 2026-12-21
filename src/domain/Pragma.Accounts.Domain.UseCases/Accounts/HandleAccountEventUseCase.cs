using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Domain.UseCases.Accounts;

/// <summary>
/// Reacts to an account event received from the broker (profile consumer): validates it, ignores redeliveries
/// (de-duplication by message id) and projects it to the read model. An invalid event raises a
/// <see cref="BusinessException"/> (the consumer dead-letters it); any other failure is transient (the consumer retries).
/// </summary>
public sealed class HandleAccountEventUseCase(IProcessedMessageStore processed, IAccountProjectionStore projection)
{
    private static readonly string[] SupportedTypes = [AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted];

    public async Task<EventHandlingOutcome> ExecuteAsync(IncomingAccountEvent accountEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        Validate(accountEvent);
        if (!await processed.TryMarkProcessedAsync(accountEvent.MessageId, cancellationToken).ConfigureAwait(false))
        {
            return EventHandlingOutcome.Duplicate;
        }

        try
        {
            await projection.ProjectAsync(accountEvent, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The mark must not survive a failed projection, otherwise the redelivery would be ignored.
            await processed.UnmarkAsync(accountEvent.MessageId, CancellationToken.None).ConfigureAwait(false);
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
