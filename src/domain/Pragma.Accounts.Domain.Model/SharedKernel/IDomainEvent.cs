namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>A fact that happened in the domain, recorded by an aggregate root and delivered through the outbox.</summary>
public interface IDomainEvent
{
    /// <summary>Unique event id (UUID v7). It is also the broker message id used for de-duplication.</summary>
    string EventId { get; }

    /// <summary>Identifier of the aggregate that raised the event.</summary>
    string AggregateId { get; }

    /// <summary>Stable event type code (for example ACCOUNT_CREATED). Part of the published contract.</summary>
    string Type { get; }

    /// <summary>When the event happened (UTC).</summary>
    DateTimeOffset OccurredAt { get; }

    /// <summary>Version of the event contract. Bumped on breaking changes.</summary>
    string SchemaVersion { get; }
}
