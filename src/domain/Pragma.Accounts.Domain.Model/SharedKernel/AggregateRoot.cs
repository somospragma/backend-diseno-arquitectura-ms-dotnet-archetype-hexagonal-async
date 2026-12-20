namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>
/// Root of an aggregate: the only entry point to change it. It records the domain events raised by its
/// business methods; the use case delivers them to the event publisher in the same unit of work as the save.
/// </summary>
/// <typeparam name="TId">Type of the identity.</typeparam>
public abstract class AggregateRoot<TId> : Entity<TId>
    where TId : notnull
{
    private readonly List<IDomainEvent> _domainEvents = [];

    /// <summary>Creates the root with its identity.</summary>
    protected AggregateRoot(TId id)
        : base(id)
    {
    }

    /// <summary>Events raised and not yet dequeued, in the order they happened.</summary>
    public IReadOnlyList<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();

    /// <summary>Returns the pending events and clears them.</summary>
    public IReadOnlyList<IDomainEvent> DequeueEvents()
    {
        var pending = _domainEvents.ToArray();
        _domainEvents.Clear();
        return pending;
    }

    /// <summary>Records a domain event.</summary>
    protected void Raise(IDomainEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        _domainEvents.Add(domainEvent);
    }
}
