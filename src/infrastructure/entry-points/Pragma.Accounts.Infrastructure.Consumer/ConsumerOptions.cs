using System.ComponentModel.DataAnnotations;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>Settings of the Service Bus consumer worker (section "Consumer"). Validated at startup.</summary>
public sealed class ConsumerOptions : IValidatableObject
{
    public const string Section = "Consumer";

    /// <summary>Runs the consumer in this process. Disabled by default: the worker is opt-in.</summary>
    public bool Enabled { get; set; }

    /// <summary>Queue (or topic subscription path) the worker reads from. Required when enabled.</summary>
    public string? QueueName { get; set; }

    /// <summary>Namespace host, e.g. my-namespace.servicebus.windows.net. Authenticates with DefaultAzureCredential (managed identity).</summary>
    public string? FullyQualifiedNamespace { get; set; }

    /// <summary>Connection string, only for the local emulator. Never commit it.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Messages processed in parallel.</summary>
    [Range(1, 100)]
    public int MaxConcurrentCalls { get; set; } = 4;

    /// <summary>Deliveries after which a failing message is dead-lettered explicitly.</summary>
    [Range(1, 100)]
    public int MaxDeliveryCount { get; set; } = 5;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(QueueName))
        {
            yield return new ValidationResult("QueueName is required when the consumer is enabled", [nameof(QueueName)]);
        }

        if (string.IsNullOrWhiteSpace(FullyQualifiedNamespace) == string.IsNullOrWhiteSpace(ConnectionString))
        {
            yield return new ValidationResult(
                "Set exactly one of FullyQualifiedNamespace (managed identity) or ConnectionString (local emulator)",
                [nameof(FullyQualifiedNamespace), nameof(ConnectionString)]);
        }
    }
}
