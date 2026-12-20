using System.ComponentModel.DataAnnotations;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Messaging;

/// <summary>Settings of the Azure Service Bus adapter (section "Messaging:ServiceBus"). Validated at startup.</summary>
public sealed class ServiceBusOptions : IValidatableObject
{
    public const string Section = "Messaging:ServiceBus";

    /// <summary>Namespace host, e.g. my-namespace.servicebus.windows.net. Authenticates with DefaultAzureCredential (managed identity).</summary>
    public string? FullyQualifiedNamespace { get; set; }

    /// <summary>Connection string, only for the local emulator. Never commit it: use an environment variable or Key Vault.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Queue (or topic) that receives the domain events.</summary>
    [Required]
    [StringLength(260, MinimumLength = 1)]
    public string QueueName { get; set; } = string.Empty;

    /// <summary>SDK retries of transient failures per send.</summary>
    [Range(0, 10)]
    public int MaxRetries { get; set; } = 3;

    /// <summary>Time limit of a single send attempt.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "00:05:00")]
    public TimeSpan TryTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var hasNamespace = !string.IsNullOrWhiteSpace(FullyQualifiedNamespace);
        var hasConnection = !string.IsNullOrWhiteSpace(ConnectionString);
        if (hasNamespace == hasConnection)
        {
            yield return new ValidationResult(
                "Set exactly one of FullyQualifiedNamespace (managed identity) or ConnectionString (local emulator)",
                [nameof(FullyQualifiedNamespace), nameof(ConnectionString)]);
        }
    }
}

/// <summary>
/// Sends outbox entries to Service Bus. The message id is the event id, so the broker's duplicate
/// detection absorbs the redeliveries that an at-least-once dispatcher can produce.
/// </summary>
internal sealed class ServiceBusEventBroker(ServiceBusSender sender) : IEventBroker
{
    public async Task SendAsync(OutboxEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var message = new ServiceBusMessage(entry.Payload)
        {
            MessageId = entry.Id,
            ContentType = "application/json",
            Subject = entry.Type,
            CorrelationId = entry.CorrelationId,
        };
        message.ApplicationProperties["eventType"] = entry.Type;
        message.ApplicationProperties["schemaVersion"] = DomainEvent.CurrentSchemaVersion;
        if (entry.CorrelationId is not null)
        {
            message.ApplicationProperties["correlationId"] = entry.CorrelationId;
        }

        try
        {
            await sender.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceBusException ex)
        {
            throw new TechnicalException(ErrorCatalog.EventPublisherUnavailable, "Event could not be published", ex);
        }
    }
}

/// <summary>Readiness: opens the sender link to the queue (needs only the Send claim).</summary>
internal sealed class ServiceBusHealthCheck(ServiceBusSender sender) : IHealthCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var batch = await sender.CreateMessageBatchAsync(timeout.Token).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Service Bus is not reachable", ex);
        }
    }
}

public static class MessagingServiceCollectionExtensions
{
    /// <summary>Registers Azure Service Bus as the broker used by the outbox dispatcher.</summary>
    public static IServiceCollection AddServiceBusEventBroker(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ServiceBusOptions>()
            .Bind(configuration.GetSection(ServiceBusOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton(sp => CreateClient(sp.GetRequiredService<IOptions<ServiceBusOptions>>().Value));
        services.AddSingleton(sp => sp.GetRequiredService<ServiceBusClient>()
            .CreateSender(sp.GetRequiredService<IOptions<ServiceBusOptions>>().Value.QueueName));
        services.AddSingleton<IEventBroker, ServiceBusEventBroker>();
        services.AddHealthChecks().AddCheck<ServiceBusHealthCheck>("servicebus", tags: ["ready"]);
        return services;
    }

    internal static ServiceBusClient CreateClient(ServiceBusOptions options)
    {
        var clientOptions = new ServiceBusClientOptions
        {
            RetryOptions = new ServiceBusRetryOptions
            {
                Mode = ServiceBusRetryMode.Exponential,
                MaxRetries = options.MaxRetries,
                TryTimeout = options.TryTimeout,
            },
        };
        return string.IsNullOrWhiteSpace(options.ConnectionString)
            ? new ServiceBusClient(options.FullyQualifiedNamespace, new DefaultAzureCredential(), clientOptions)
            : new ServiceBusClient(options.ConnectionString, clientOptions);
    }
}
