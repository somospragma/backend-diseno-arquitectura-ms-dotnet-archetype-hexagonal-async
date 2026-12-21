using Pragma.Accounts.Domain.Model.SharedKernel;
namespace Pragma.Accounts.Tests.Domain;
/// <summary>The DDD bases of the shared kernel: identity equality, recorded events and the domain event contract.</summary>
public sealed class SharedKernelTests
{
    private static readonly DateTimeOffset At = new(2026, 2, 1, 8, 30, 0, TimeSpan.Zero);
    private sealed class Line(string id) : Entity<string>(id);
    private sealed class OtherLine(string id) : Entity<string>(id);
    private sealed class Order(string id) : AggregateRoot<string>(id)
    {
        public void Place(string note) => Raise(new Placed(DomainEvent.NewEventId(At), Id, At, note));
        public void RaiseNull() => Raise(null!);
    }
    private sealed record Placed(string EventId, string AggregateId, DateTimeOffset OccurredAt, string Note) : DomainEvent(EventId, AggregateId, OccurredAt)
    {
        public override string Type => "ORDER_PLACED";
    }
    [Fact]
    public void Entity_EqualityIsByTypeAndIdentity()
    {
        Assert.Equal(new Line("1"), new Line("1"));
        Assert.Equal(new Line("1").GetHashCode(), new Line("1").GetHashCode());
        Assert.NotEqual(new Line("1"), new Line("2"));
        Assert.False(new Line("1").Equals(new OtherLine("1")));
        Assert.False(new Line("1").Equals((object?)null));
        Assert.False(new Line("1").Equals(null));
        Assert.False(new Line("1").Equals("1"));
        var same = new Line("1");
        Assert.True(same.Equals(same));
    }
    [Fact]
    public void Entity_RequiresAnIdentity() =>
        Assert.Throws<ArgumentNullException>(() => new Line(null!));
    [Fact]
    public void AggregateRoot_RecordsEventsInOrder_AndDequeueReturnsAndClearsThem()
    {
        var order = new Order("o-1");
        Assert.Empty(order.DomainEvents);
        order.Place("first");
        order.Place("second");
        Assert.Equal(2, order.DomainEvents.Count);
        var dequeued = order.DequeueEvents();
        Assert.Equal(["first", "second"], dequeued.Cast<Placed>().Select(e => e.Note));
        Assert.Empty(order.DomainEvents);
        Assert.Empty(order.DequeueEvents());
    }
    [Fact]
    public void AggregateRoot_DomainEventsReadDoesNotClear()
    {
        var order = new Order("o-2");
        order.Place("kept");
        Assert.Single(order.DomainEvents);
        Assert.Single(order.DomainEvents);
    }
    [Fact]
    public void AggregateRoot_RejectsNullEvents() =>
        Assert.Throws<ArgumentNullException>(() => new Order("o-3").RaiseNull());
    [Fact]
    public void DomainEvent_CarriesIdentityTimeTypeAndSchemaVersion()
    {
        var order = new Order("o-4");
        order.Place("x");
        var domainEvent = order.DomainEvents.Single();
        Assert.Equal("o-4", domainEvent.AggregateId);
        Assert.Equal(At, domainEvent.OccurredAt);
        Assert.Equal("ORDER_PLACED", domainEvent.Type);
        Assert.Equal(DomainEvent.CurrentSchemaVersion, domainEvent.SchemaVersion);
        Assert.Equal(7, Guid.Parse(domainEvent.EventId).Version);
    }
    [Fact]
    public void NewEventId_IsTimeOrdered()
    {
        var first = DomainEvent.NewEventId(At);
        var second = DomainEvent.NewEventId(At.AddMinutes(1));
        Assert.True(string.CompareOrdinal(first, second) < 0);
    }
}
