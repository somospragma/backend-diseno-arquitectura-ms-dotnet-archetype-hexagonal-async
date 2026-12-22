using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>A broker message reduced to what the processor needs (no Azure SDK types, so it can be tested with doubles).</summary>
/// <param name="MessageId">Broker message id (the event id).</param>
/// <param name="Body">UTF-8 text of the body (the published JSON event).</param>
/// <param name="CorrelationId">Correlation id from the application properties or the message.</param>
/// <param name="DeliveryCount">How many times the broker delivered the message (starts at 1).</param>
internal sealed record ConsumedMessage(string MessageId, string Body, string? CorrelationId, int DeliveryCount);

/// <summary>Settles one message with the broker.</summary>
internal interface IMessageSettlement
{
    Task CompleteAsync(CancellationToken cancellationToken);

    Task AbandonAsync(CancellationToken cancellationToken);

    Task DeadLetterAsync(string reason, string description, CancellationToken cancellationToken);
}

/// <summary>Business metrics of the consumer (meter Pragma.Accounts.Consumer).</summary>
internal static class ConsumerMetrics
{
    public const string MeterName = "Pragma.Accounts.Consumer";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    public static Counter<long> Processed { get; } = Meter.CreateCounter<long>("consumer.processed", "{message}", "Messages processed and completed");

    public static Counter<long> Duplicates { get; } = Meter.CreateCounter<long>("consumer.duplicates", "{message}", "Redelivered messages ignored by de-duplication");

    public static Counter<long> InProgress { get; } = Meter.CreateCounter<long>("consumer.in_progress", "{message}", "Redeliveries left unsettled because the message is still reserved");

    public static Counter<long> Abandoned { get; } = Meter.CreateCounter<long>("consumer.abandoned", "{message}", "Messages released for immediate redelivery after a concurrency conflict");

    public static Counter<long> Deferred { get; } = Meter.CreateCounter<long>("consumer.deferred", "{message}", "Messages left unsettled after a transient failure, to be retried when the lock expires");

    public static Counter<long> DeadLettered { get; } = Meter.CreateCounter<long>("consumer.dead_lettered", "{message}", "Messages sent to the dead-letter queue");
}

/// <summary>
/// Processes one message at a time with the settlement rules of the worker: complete only after processing,
/// leave unsettled a message still reserved by another delivery, dead-letter invalid messages (malformed, unknown
/// type or schema version) and rejected ones. A transient failure is left unsettled, so it returns when the lock
/// expires; only a concurrency conflict or a shutdown abandons (immediate redelivery). On delivery
/// <see cref="ConsumerOptions.MaxDeliveryCount"/> a failure is dead-lettered. It never throws (except on shutdown): a
/// failing message cannot stop the processor.
/// </summary>
internal sealed partial class AccountEventMessageProcessor(
    IServiceScopeFactory scopes,
    IOptions<ConsumerOptions> options,
    ILogger<AccountEventMessageProcessor> logger)
{
    public const string InvalidMessageReason = "InvalidMessage";
    public const string MaxDeliveryCountReason = "MaxDeliveryCountExceeded";
    public const string CorrelationScopeKey = "correlationId";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task ProcessAsync(ConsumedMessage message, IMessageSettlement settlement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(settlement);
        using var scope = logger.BeginScope(new Dictionary<string, object> { [CorrelationScopeKey] = message.CorrelationId ?? message.MessageId });
        try
        {
            var incoming = Parse(message);
            await using var serviceScope = scopes.CreateAsyncScope();
            var useCase = serviceScope.ServiceProvider.GetRequiredService<HandleAccountEventUseCase>();
            var outcome = await useCase.ExecuteAsync(incoming, options.Value.ReservationLease, cancellationToken).ConfigureAwait(false);
            if (outcome == EventHandlingOutcome.InProgress)
            {
                // Not completed: the event may never have been projected. Not abandoned: that redelivers at once and
                // spends the delivery count. Left unsettled, it returns when the lock expires.
                LogInProgress(logger, message.MessageId, message.DeliveryCount);
                ConsumerMetrics.InProgress.Add(1);
                return;
            }

            // The work is done: a shutdown must not stop the settlement. If it fails, the message comes back, is found
            // as processed and is completed then.
            if (await SettleAsync(() => settlement.CompleteAsync(CancellationToken.None), "complete").ConfigureAwait(false))
            {
                (outcome == EventHandlingOutcome.Duplicate ? ConsumerMetrics.Duplicates : ConsumerMetrics.Processed).Add(1);
            }
        }
        catch (Exception ex) when (ex is InvalidMessageException or (BusinessException and not ConcurrencyException))
        {
            LogInvalid(logger, message.MessageId, ex.Message);
            await SettleAsync(() => settlement.DeadLetterAsync(InvalidMessageReason, Truncate(ex.Message), CancellationToken.None), "dead-letter").ConfigureAwait(false);
            ConsumerMetrics.DeadLettered.Add(1);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown: release the message so another instance gets it right away.
            await SettleAsync(() => settlement.AbandonAsync(CancellationToken.None), "abandon").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await HandleFailureAsync(message, settlement, ex).ConfigureAwait(false);
        }
    }

    private async Task HandleFailureAsync(ConsumedMessage message, IMessageSettlement settlement, Exception ex)
    {
        if (message.DeliveryCount >= options.Value.MaxDeliveryCount)
        {
            LogGaveUp(logger, ex, message.MessageId, message.DeliveryCount);
            await SettleAsync(() => settlement.DeadLetterAsync(MaxDeliveryCountReason, Truncate(ex.Message), CancellationToken.None), "dead-letter").ConfigureAwait(false);
            ConsumerMetrics.DeadLettered.Add(1);
            return;
        }

        if (ex is ConcurrencyException)
        {
            // The state changed while processing: repeating it right away is worth it.
            LogConflict(logger, ex, message.MessageId, message.DeliveryCount);
            await SettleAsync(() => settlement.AbandonAsync(CancellationToken.None), "abandon").ConfigureAwait(false);
            ConsumerMetrics.Abandoned.Add(1);
            return;
        }

        // A dependency failed. Abandoning would redeliver at once and spend every delivery within seconds of an outage.
        // Left unsettled, the message returns when the lock expires: that is the pause before the next attempt.
        LogDeferred(logger, ex, message.MessageId, message.DeliveryCount);
        ConsumerMetrics.Deferred.Add(1);
    }

    /// <summary>A settlement failure (lock lost, connection closed) is logged: the broker redelivers the message.</summary>
    private async Task<bool> SettleAsync(Func<Task> settle, string operation)
    {
        try
        {
            await settle().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            LogSettleFailed(logger, ex, operation);
            return false;
        }
    }

    private static IncomingAccountEvent Parse(ConsumedMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.MessageId))
        {
            throw new InvalidMessageException("The message has no message id");
        }

        AccountEventPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<AccountEventPayload>(message.Body, Json);
        }
        catch (JsonException ex)
        {
            throw new InvalidMessageException($"The body is not a valid account event: {ex.Message}");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.AccountId) || string.IsNullOrWhiteSpace(payload.Type)
            || string.IsNullOrWhiteSpace(payload.SchemaVersion) || payload.OccurredAt is null)
        {
            throw new InvalidMessageException("The event lacks accountId, type, occurredAt or schemaVersion");
        }

        return new IncomingAccountEvent(message.MessageId, payload.Type, payload.AccountId, payload.OccurredAt.Value, payload.SchemaVersion);
    }

    private static string Truncate(string text) => text.Length <= MaxDescriptionLength ? text : text[..MaxDescriptionLength];

    private const int MaxDescriptionLength = 1000;

    [LoggerMessage(Level = LogLevel.Information, Message = "Message {MessageId} is still reserved on delivery {DeliveryCount}; it was left unsettled")]
    private static partial void LogInProgress(ILogger logger, string messageId, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} is invalid and was dead-lettered: {Reason}")]
    private static partial void LogInvalid(ILogger logger, string messageId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Message {MessageId} failed {DeliveryCount} deliveries and was dead-lettered")]
    private static partial void LogGaveUp(ILogger logger, Exception exception, string messageId, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} hit a concurrency conflict on delivery {DeliveryCount}; it was abandoned for immediate redelivery")]
    private static partial void LogConflict(ILogger logger, Exception exception, string messageId, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} failed on delivery {DeliveryCount}; it was left unsettled until its lock expires")]
    private static partial void LogDeferred(ILogger logger, Exception exception, string messageId, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not {Operation} the message; the broker will redeliver it")]
    private static partial void LogSettleFailed(ILogger logger, Exception exception, string operation);
}

/// <summary>The published event JSON (docs/schemas/account-event.v1.schema.json) as read by the consumer.</summary>
internal sealed record AccountEventPayload(string? AccountId, string? EventId, string? Type, DateTimeOffset? OccurredAt, string? SchemaVersion);

/// <summary>The message cannot be understood: retrying will not help, so it is dead-lettered.</summary>
internal sealed class InvalidMessageException(string message) : Exception(message);
