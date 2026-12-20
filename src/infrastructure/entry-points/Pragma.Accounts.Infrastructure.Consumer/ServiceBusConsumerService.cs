using System.Diagnostics.CodeAnalysis;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>
/// Hosts the <see cref="ServiceBusProcessor"/>. Manual settlement (AutoCompleteMessages = false): the message is
/// completed only after processing. All the decisions live in <see cref="AccountEventMessageProcessor"/>; this class
/// is the thin SDK wiring (excluded from coverage: it needs a real broker).
/// </summary>
[ExcludeFromCodeCoverage(Justification = "Thin Azure SDK wiring; the settlement rules are tested in AccountEventMessageProcessor.")]
internal sealed partial class ServiceBusConsumerService(
    IOptions<ConsumerOptions> options,
    AccountEventMessageProcessor processor,
    ILogger<ServiceBusConsumerService> logger) : BackgroundService
{
    private const string CorrelationProperty = "correlationId";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        await using var client = string.IsNullOrWhiteSpace(settings.ConnectionString)
            ? new ServiceBusClient(settings.FullyQualifiedNamespace, new DefaultAzureCredential())
            : new ServiceBusClient(settings.ConnectionString);
        await using var serviceBusProcessor = client.CreateProcessor(
            settings.QueueName,
            new ServiceBusProcessorOptions { AutoCompleteMessages = false, MaxConcurrentCalls = settings.MaxConcurrentCalls });
        serviceBusProcessor.ProcessMessageAsync += args => OnMessageAsync(args, stoppingToken);
        serviceBusProcessor.ProcessErrorAsync += args =>
        {
            LogProcessorError(logger, args.Exception, args.ErrorSource.ToString());
            return Task.CompletedTask;
        };
        await serviceBusProcessor.StartProcessingAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }

        await serviceBusProcessor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private Task OnMessageAsync(ProcessMessageEventArgs args, CancellationToken stoppingToken)
    {
        var message = args.Message;
        var correlationId = message.ApplicationProperties.TryGetValue(CorrelationProperty, out var value) ? value?.ToString() : message.CorrelationId;
        var consumed = new ConsumedMessage(message.MessageId, message.Body.ToString(), correlationId, message.DeliveryCount);
        return processor.ProcessAsync(consumed, new Settlement(args), stoppingToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Service Bus processor error from {ErrorSource}")]
    private static partial void LogProcessorError(ILogger logger, Exception exception, string errorSource);

    private sealed class Settlement(ProcessMessageEventArgs args) : IMessageSettlement
    {
        public Task CompleteAsync(CancellationToken cancellationToken) => args.CompleteMessageAsync(args.Message, cancellationToken);

        public Task AbandonAsync(CancellationToken cancellationToken) => args.AbandonMessageAsync(args.Message, cancellationToken: cancellationToken);

        public Task DeadLetterAsync(string reason, string description, CancellationToken cancellationToken) =>
            args.DeadLetterMessageAsync(args.Message, reason, description, cancellationToken);
    }
}
