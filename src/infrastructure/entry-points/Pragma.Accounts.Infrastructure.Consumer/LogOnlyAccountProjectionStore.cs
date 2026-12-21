using Microsoft.Extensions.Logging;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>
/// Default read model of the example: it only records that the event was projected. Replace it with a real
/// projection (a table, a search index) by registering another <see cref="IAccountProjectionStore"/> before the consumer.
/// </summary>
internal sealed partial class LogOnlyAccountProjectionStore(ILogger<LogOnlyAccountProjectionStore> logger) : IAccountProjectionStore
{
    public Task ProjectAsync(IncomingAccountEvent accountEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        LogProjected(logger, accountEvent.EventType, accountEvent.AccountId, accountEvent.MessageId);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Projected {EventType} of account {AccountId} (message {MessageId})")]
    private static partial void LogProjected(ILogger logger, string eventType, string accountId, string messageId);
}
