using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

/// <summary>Event types published by the domain. They map to the codes of the message contract (docs/asyncapi.yaml).</summary>
public static class AccountEventTypes
{
    public const string Created = "ACCOUNT_CREATED";
    public const string Updated = "ACCOUNT_UPDATED";
    public const string Deleted = "ACCOUNT_DELETED";
}

/// <summary>An account was opened (published as ACCOUNT_CREATED).</summary>
public sealed record AccountOpened(string EventId, string AggregateId, DateTimeOffset OccurredAt)
    : DomainEvent(EventId, AggregateId, OccurredAt)
{
    public override string Type => AccountEventTypes.Created;
}

/// <summary>The mutable data or the status of an account changed (published as ACCOUNT_UPDATED).</summary>
public sealed record AccountUpdated(string EventId, string AggregateId, DateTimeOffset OccurredAt)
    : DomainEvent(EventId, AggregateId, OccurredAt)
{
    public override string Type => AccountEventTypes.Updated;
}

/// <summary>An account was soft deleted (published as ACCOUNT_DELETED).</summary>
public sealed record AccountDeleted(string EventId, string AggregateId, DateTimeOffset OccurredAt)
    : DomainEvent(EventId, AggregateId, OccurredAt)
{
    public override string Type => AccountEventTypes.Deleted;
}
