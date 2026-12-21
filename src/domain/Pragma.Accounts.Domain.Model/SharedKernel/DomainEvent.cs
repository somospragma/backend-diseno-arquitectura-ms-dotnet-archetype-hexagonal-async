namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>Base of the domain events: identity, aggregate, time and contract version.</summary>
/// <param name="EventId">Unique event id (UUID v7).</param>
/// <param name="AggregateId">Identifier of the aggregate that raised the event.</param>
/// <param name="OccurredAt">When the event happened (UTC).</param>
public abstract record DomainEvent(string EventId, string AggregateId, DateTimeOffset OccurredAt) : IDomainEvent
{
    /// <summary>Version of the event contract (docs/schemas/account-event.v1.schema.json).</summary>
    public const string CurrentSchemaVersion = "1.0";

    /// <summary>Stable event type code.</summary>
    public abstract string Type { get; }

    /// <summary>Version of the event contract.</summary>
    public virtual string SchemaVersion => CurrentSchemaVersion;

    /// <summary>Creates a time-ordered event id (UUID v7).</summary>
    public static string NewEventId(DateTimeOffset at) => Guid.CreateVersion7(at).ToString();
}
