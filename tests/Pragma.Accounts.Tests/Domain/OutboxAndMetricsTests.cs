using System.Diagnostics.Metrics;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Domain;

public sealed class OutboxAndMetricsTests
{
    private static readonly OutboxPolicy Policy = new(BatchSize: 10, MaxAttempts: 3, BaseDelay: TimeSpan.FromSeconds(5), MaxDelay: TimeSpan.FromSeconds(30));

    private readonly IOutboxStore _store = Substitute.For<IOutboxStore>();
    private readonly RecordingBroker _broker = new();
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static OutboxEntry Entry(string id = "evt-1", int attempts = 0) =>
        new(id, AccountEventTypes.Created, """{"accountId":"a"}""", "corr-1", TestData.Now, attempts);

    private DispatchOutboxUseCase UseCase() => new(_store, _broker, _clock, Policy);

    [Fact]
    public async Task Dispatch_SendsEveryDueEntryAndMarksItSent()
    {
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([Entry("e1"), Entry("e2")]);

        var result = await UseCase().ExecuteAsync(_ct);

        Assert.Equal(new OutboxDispatchResult(2, 0, 0), result);
        Assert.Equal(["e1", "e2"], _broker.Sent.Select(e => e.Id));
        await _store.Received(1).MarkSentAsync("e1", TestData.Now, _ct);
        await _store.Received(1).MarkSentAsync("e2", TestData.Now, _ct);
    }

    [Fact]
    public async Task Dispatch_WithNothingDue_DoesNothing()
    {
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([]);

        Assert.Equal(new OutboxDispatchResult(0, 0, 0), await UseCase().ExecuteAsync(_ct));
    }

    [Fact]
    public async Task Dispatch_BrokerFailure_SchedulesRetryWithExponentialBackoff()
    {
        _broker.FailWith = new TechnicalException(ErrorCatalog.EventPublisherUnavailable, "down");
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([Entry(attempts: 1)]);

        var result = await UseCase().ExecuteAsync(_ct);

        Assert.Equal(new OutboxDispatchResult(0, 1, 0), result);
        // Second failed attempt: BaseDelay * 2^(2-1) = 10 seconds.
        await _store.Received(1).MarkRetryAsync(
            "evt-1", 2, TestData.Now + TimeSpan.FromSeconds(10), Arg.Is<string>(e => e.Contains("down", StringComparison.Ordinal)), _ct);
        await _store.DidNotReceive().MarkSentAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_AfterMaxAttempts_DeadLettersTheEntry()
    {
        _broker.FailWith = new TechnicalException(ErrorCatalog.EventPublisherUnavailable);
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([Entry(attempts: Policy.MaxAttempts - 1)]);

        var result = await UseCase().ExecuteAsync(_ct);

        Assert.Equal(new OutboxDispatchResult(0, 0, 1), result);
        await _store.Received(1).MarkDeadLetteredAsync("evt-1", Policy.MaxAttempts, Arg.Any<string>(), _ct);
        await _store.DidNotReceive().MarkRetryAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_OneFailureDoesNotBlockTheRestOfTheBatch()
    {
        var broker = Substitute.For<IEventBroker>();
        broker.SendAsync(Arg.Is<OutboxEntry>(e => e.Id == "bad"), _ct).Returns(_ => throw new InvalidOperationException("boom"));
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([Entry("bad"), Entry("good")]);

        var result = await new DispatchOutboxUseCase(_store, broker, _clock, Policy).ExecuteAsync(_ct);

        Assert.Equal(new OutboxDispatchResult(1, 1, 0), result);
        await _store.Received(1).MarkSentAsync("good", TestData.Now, _ct);
    }

    [Fact]
    public async Task Dispatch_Cancellation_IsNotTreatedAsAFailure()
    {
        var broker = Substitute.For<IEventBroker>();
        broker.SendAsync(Arg.Any<OutboxEntry>(), Arg.Any<CancellationToken>()).Returns(_ => throw new OperationCanceledException());
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([Entry()]);

        await Assert.ThrowsAsync<OperationCanceledException>(() => new DispatchOutboxUseCase(_store, broker, _clock, Policy).ExecuteAsync(_ct));
        await _store.DidNotReceive().MarkRetryAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispatch_LongErrorsAreTruncated()
    {
        _broker.FailWith = new InvalidOperationException(new string('x', 2000));
        _store.FetchDueAsync(Policy.BatchSize, TestData.Now, _ct).Returns([Entry()]);

        await UseCase().ExecuteAsync(_ct);

        await _store.Received(1).MarkRetryAsync("evt-1", 1, Arg.Any<DateTimeOffset>(), Arg.Is<string>(e => e.Length == 500), _ct);
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 30)]
    [InlineData(40, 30)]
    public void Backoff_DoublesAndIsCapped(int attempts, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), UseCase().BackoffFor(attempts));

    [Fact]
    public async Task BusinessMetrics_AreEmittedByTheUseCases()
    {
        var measurements = new List<(string Name, long Value)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == AccountMetrics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            lock (measurements)
            {
                measurements.Add((instrument.Name, value));
            }
        });
        listener.Start();
        var accounts = Substitute.For<IAccountRepository>();
        accounts.AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), TestData.Rev(1)));
        accounts.UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), TestData.Rev(2)));
        accounts.FindByIdAsync("acc-1", _ct).Returns(_ => TestData.Stored());

        await new CreateAccountUseCase(accounts, Substitute.For<IEventPublisher>(), new PassthroughUnitOfWork(), _clock)
            .ExecuteAsync(TestData.NewAccount(), TestData.Owner, _ct);
        await new PatchAccountUseCase(accounts, new NoCache(), Substitute.For<IEventPublisher>(), new PassthroughUnitOfWork(), _clock)
            .ExecuteAsync("acc-1", new AccountPatch(Balance: 1m), TestData.Rev(1), TestData.Owner, _ct);
        await new DeleteAccountUseCase(accounts, new NoCache(), Substitute.For<IEventPublisher>(), new PassthroughUnitOfWork(), _clock)
            .ExecuteAsync("acc-1", null, TestData.Admin, _ct);
        listener.RecordObservableInstruments();

        lock (measurements)
        {
            Assert.Contains(("accounts.created", 1L), measurements);
            Assert.Contains(("accounts.updated", 1L), measurements);
            Assert.Contains(("accounts.deleted", 1L), measurements);
        }
    }
}
