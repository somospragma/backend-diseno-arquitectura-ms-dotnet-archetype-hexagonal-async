using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Consumer;
namespace Pragma.Accounts.Tests.Profiles.Consumer;

internal sealed class InMemoryProcessedMessageStore : IProcessedMessageStore
{
    private readonly ConcurrentDictionary<string, bool> _processed = new();
    public bool Contains(string id) => _processed.ContainsKey(id);
    public bool IsProcessed(string id) => _processed.TryGetValue(id, out var done) && done;
    public Task<MessageReservation> TryBeginAsync(string messageId, TimeSpan lease, CancellationToken cancellationToken)
    {
        if (_processed.TryAdd(messageId, false))
        {
            return Task.FromResult(MessageReservation.Reserved);
        }
        return Task.FromResult(IsProcessed(messageId) ? MessageReservation.AlreadyProcessed : MessageReservation.InProgress);
    }
    public Task CompleteAsync(string messageId, CancellationToken cancellationToken)
    {
        _processed[messageId] = true;
        return Task.CompletedTask;
    }
    public Task ReleaseAsync(string messageId, CancellationToken cancellationToken)
    {
        _processed.TryRemove(KeyValuePair.Create(messageId, false));
        return Task.CompletedTask;
    }
}
internal sealed class RecordingProjectionStore : IAccountProjectionStore
{
    public List<IncomingAccountEvent> Projected { get; } = [];
    public Exception? FailWith { get; set; }
    public Action? OnProject { get; set; }
    public Task ProjectAsync(IncomingAccountEvent accountEvent, CancellationToken cancellationToken)
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }
        OnProject?.Invoke();
        Projected.Add(accountEvent);
        return Task.CompletedTask;
    }
}
internal sealed class RecordingSettlement : IMessageSettlement
{
    public List<string> Calls { get; } = [];
    public string? DeadLetterReason { get; private set; }
    public Exception? FailOnComplete { get; set; }
    public Exception? FailOnDeadLetter { get; set; }
    public Task CompleteAsync(CancellationToken cancellationToken)
    {
        Calls.Add("complete");
        return FailOnComplete is null ? Task.CompletedTask : Task.FromException(FailOnComplete);
    }
    public Task AbandonAsync(CancellationToken cancellationToken)
    {
        Calls.Add("abandon");
        return Task.CompletedTask;
    }
    public Task DeadLetterAsync(string reason, string description, CancellationToken cancellationToken)
    {
        Calls.Add("deadletter");
        DeadLetterReason = reason;
        return FailOnDeadLetter is null ? Task.CompletedTask : Task.FromException(FailOnDeadLetter);
    }
}
/// <summary>The settlement rules of the Service Bus consumer worker, tested without Azure.</summary>
public sealed class AccountEventMessageProcessorTests
{
    private const string ValidBody = """{"accountId":"acc-1","eventId":"evt-1","type":"ACCOUNT_CREATED","occurredAt":"2026-01-15T10:00:00+00:00","schemaVersion":"1.0"}""";
    private readonly InMemoryProcessedMessageStore _processed = new();
    private readonly RecordingProjectionStore _projection = new();
    private readonly RecordingSettlement _settlement = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private AccountEventMessageProcessor Processor(int maxDeliveryCount = 3)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IProcessedMessageStore>(_processed);
        services.AddSingleton<IAccountProjectionStore>(_projection);
        services.AddScoped<HandleAccountEventUseCase>();
        return new AccountEventMessageProcessor(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ConsumerOptions { MaxDeliveryCount = maxDeliveryCount }),
            NullLogger<AccountEventMessageProcessor>.Instance);
    }
    private static ConsumedMessage Message(string body = ValidBody, string id = "evt-1", int deliveryCount = 1) => new(id, body, "corr-1", deliveryCount);
    [Fact]
    public async Task ValidMessage_IsProjected_ThenCompleted()
    {
        await Processor().ProcessAsync(Message(), _settlement, _ct);
        var projected = Assert.Single(_projection.Projected);
        Assert.Equal(("evt-1", AccountEventTypes.Created, "acc-1", "1.0"), (projected.MessageId, projected.EventType, projected.AccountId, projected.SchemaVersion));
        Assert.Equal(["complete"], _settlement.Calls);
    }
    [Fact]
    public async Task Redelivery_IsCompletedWithoutProjectingAgain()
    {
        var processor = Processor();
        await processor.ProcessAsync(Message(), _settlement, _ct);
        await processor.ProcessAsync(Message(deliveryCount: 2), _settlement, _ct);
        Assert.Single(_projection.Projected);
        Assert.Equal(["complete", "complete"], _settlement.Calls);
    }
    [Fact]
    public async Task AMessageReservedByAnotherDelivery_IsLeftUnsettled()
    {
        await _processed.TryBeginAsync("evt-1", TimeSpan.FromMinutes(2), _ct);
        await Processor().ProcessAsync(Message(deliveryCount: 2), _settlement, _ct);
        Assert.Empty(_settlement.Calls);
        Assert.Empty(_projection.Projected);
    }
    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"accountId":"acc-1","type":"ACCOUNT_CREATED","schemaVersion":"1.0"}""")]
    [InlineData("""{"accountId":"acc-1","type":"SOMETHING_ELSE","occurredAt":"2026-01-15T10:00:00+00:00","schemaVersion":"1.0"}""")]
    [InlineData("""{"accountId":"acc-1","type":"ACCOUNT_CREATED","occurredAt":"2026-01-15T10:00:00+00:00","schemaVersion":"2.0"}""")]
    public async Task InvalidMessage_IsDeadLetteredExplicitly_AndNeverRetried(string body)
    {
        await Processor().ProcessAsync(Message(body), _settlement, _ct);
        Assert.Equal(["deadletter"], _settlement.Calls);
        Assert.Equal(AccountEventMessageProcessor.InvalidMessageReason, _settlement.DeadLetterReason);
        Assert.Empty(_projection.Projected);
    }
    [Fact]
    public async Task MessageWithoutId_IsDeadLettered()
    {
        await Processor().ProcessAsync(Message(id: " "), _settlement, _ct);
        Assert.Equal(["deadletter"], _settlement.Calls);
    }
    [Fact]
    public async Task TransientFailure_LeavesTheMessageUnsettled_AndReleasesTheReservation()
    {
        _projection.FailWith = new TechnicalException(ErrorCatalog.DatabaseUnavailable);
        var processor = Processor();
        await processor.ProcessAsync(Message(), _settlement, _ct);
        Assert.Empty(_settlement.Calls);
        Assert.False(_processed.Contains("evt-1"));
        _projection.FailWith = null;
        await processor.ProcessAsync(Message(deliveryCount: 2), _settlement, _ct);
        Assert.Equal(["complete"], _settlement.Calls);
        Assert.Single(_projection.Projected);
    }
    [Fact]
    public async Task ADependencyOutageOfAFewSeconds_DoesNotSendTheMessageToTheDeadLetterQueue()
    {
        // The broker: an abandoned message comes back at once, an unsettled one when its lock expires.
        var lockDuration = TimeSpan.FromMinutes(1);
        var outage = TimeSpan.FromSeconds(10);
        var elapsed = TimeSpan.Zero;
        var processor = Processor(maxDeliveryCount: 5);
        for (var delivery = 1; delivery <= 5 && !_settlement.Calls.Contains("complete") && !_settlement.Calls.Contains("deadletter"); delivery++)
        {
            _projection.FailWith = elapsed < outage ? new TechnicalException(ErrorCatalog.DatabaseUnavailable) : null;
            var settled = _settlement.Calls.Count;
            await processor.ProcessAsync(Message(deliveryCount: delivery), _settlement, _ct);
            elapsed += _settlement.Calls.Count == settled ? lockDuration : TimeSpan.Zero;
        }
        Assert.Equal(["complete"], _settlement.Calls);
        Assert.Single(_projection.Projected);
    }
    [Fact]
    public async Task AConcurrencyConflict_IsAbandonedToBeRetriedAtOnce_NotDeadLettered()
    {
        _projection.FailWith = new ConcurrencyException();
        await Processor().ProcessAsync(Message(), _settlement, _ct);
        Assert.Equal(["abandon"], _settlement.Calls);
        Assert.False(_processed.Contains("evt-1"));
    }
    [Fact]
    public async Task TransientFailure_OnTheLastDelivery_IsDeadLettered()
    {
        _projection.FailWith = new InvalidOperationException("still failing");
        await Processor(maxDeliveryCount: 3).ProcessAsync(Message(deliveryCount: 3), _settlement, _ct);
        Assert.Equal(["deadletter"], _settlement.Calls);
        Assert.Equal(AccountEventMessageProcessor.MaxDeliveryCountReason, _settlement.DeadLetterReason);
    }
    [Fact]
    public async Task AFailingSettlement_NeverStopsTheProcessor()
    {
        _settlement.FailOnComplete = new InvalidOperationException("lock lost");
        await Processor().ProcessAsync(Message(), _settlement, _ct);
        Assert.Equal(["complete"], _settlement.Calls);
        _settlement.FailOnDeadLetter = new InvalidOperationException("link closed");
        await Processor().ProcessAsync(Message("not json", id: "other"), _settlement, _ct);
        Assert.Equal("deadletter", _settlement.Calls[^1]);
    }
    [Fact]
    public async Task Shutdown_ReleasesTheMessageForAnotherInstance()
    {
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();
        _projection.FailWith = new OperationCanceledException(shutdown.Token);
        await Processor().ProcessAsync(Message(), _settlement, shutdown.Token);
        Assert.Equal(["abandon"], _settlement.Calls);
    }
    [Fact]
    public async Task NullArguments_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Processor().ProcessAsync(null!, _settlement, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Processor().ProcessAsync(Message(), null!, _ct));
    }
}
/// <summary>The use case behind the consumer.</summary>
public sealed class HandleAccountEventUseCaseTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private readonly InMemoryProcessedMessageStore _processed = new();
    private readonly RecordingProjectionStore _projection = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private static IncomingAccountEvent Event(string id = "evt-1", string type = AccountEventTypes.Updated, string version = "1.0", string account = "acc-1") =>
        new(id, type, account, TestData.Now, version);
    [Fact]
    public async Task Projects_ThenIgnoresTheRedelivery()
    {
        var useCase = new HandleAccountEventUseCase(_processed, _projection);
        Assert.Equal(EventHandlingOutcome.Processed, await useCase.ExecuteAsync(Event(), Lease, _ct));
        Assert.Equal(EventHandlingOutcome.Duplicate, await useCase.ExecuteAsync(Event(), Lease, _ct));
        Assert.Single(_projection.Projected);
    }
    [Theory]
    [InlineData("", AccountEventTypes.Created, "1.0", "acc-1")]
    [InlineData("evt-1", "OTHER", "1.0", "acc-1")]
    [InlineData("evt-1", AccountEventTypes.Created, "2.0", "acc-1")]
    [InlineData("evt-1", AccountEventTypes.Created, "", "acc-1")]
    [InlineData("evt-1", AccountEventTypes.Created, "1.0", " ")]
    public async Task InvalidEvents_AreRejectedWithAValidationError(string id, string type, string version, string account)
    {
        var useCase = new HandleAccountEventUseCase(_processed, _projection);
        var ex = await Assert.ThrowsAsync<BusinessException>(() => useCase.ExecuteAsync(Event(id, type, version, account), Lease, _ct));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
        Assert.Empty(_projection.Projected);
        Assert.False(_processed.Contains(id));
    }
    [Fact]
    public async Task TheEventIsRecordedAsProcessed_OnlyAfterTheProjection()
    {
        var useCase = new HandleAccountEventUseCase(_processed, _projection);
        _projection.OnProject = () => Assert.False(_processed.IsProcessed("evt-1"));
        await useCase.ExecuteAsync(Event(), Lease, _ct);
        Assert.True(_processed.IsProcessed("evt-1"));
    }
    [Fact]
    public async Task AReservedEvent_IsReportedInProgress_AndNotProjected()
    {
        var useCase = new HandleAccountEventUseCase(_processed, _projection);
        await _processed.TryBeginAsync("evt-1", Lease, _ct);
        Assert.Equal(EventHandlingOutcome.InProgress, await useCase.ExecuteAsync(Event(), Lease, _ct));
        Assert.Empty(_projection.Projected);
    }
    [Fact]
    public async Task FailedProjection_ReleasesTheReservation_SoTheRetryIsProcessed()
    {
        var useCase = new HandleAccountEventUseCase(_processed, _projection);
        _projection.FailWith = new InvalidOperationException("boom");
        await Assert.ThrowsAsync<InvalidOperationException>(() => useCase.ExecuteAsync(Event(), Lease, _ct));
        Assert.False(_processed.Contains("evt-1"));
        _projection.FailWith = null;
        Assert.Equal(EventHandlingOutcome.Processed, await useCase.ExecuteAsync(Event(), Lease, _ct));
    }
    [Fact]
    public async Task NullEvent_IsRejected() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() => new HandleAccountEventUseCase(_processed, _projection).ExecuteAsync(null!, Lease, _ct));
}
public sealed class ConsumerOptionsAndRegistrationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();
    private static bool IsValid(ConsumerOptions options) =>
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options, new System.ComponentModel.DataAnnotations.ValidationContext(options), [], validateAllProperties: true);
    [Fact]
    public void Disabled_IsAlwaysValid() => Assert.True(IsValid(new ConsumerOptions()));
    [Fact]
    public void Enabled_NeedsAQueueAndExactlyOneConnectionMode()
    {
        Assert.False(IsValid(new ConsumerOptions { Enabled = true, FullyQualifiedNamespace = "ns.servicebus.windows.net" }));
        Assert.False(IsValid(new ConsumerOptions { Enabled = true, QueueName = "q" }));
        Assert.False(IsValid(new ConsumerOptions { Enabled = true, QueueName = "q", FullyQualifiedNamespace = "ns", ConnectionString = "Endpoint=sb://x/" }));
        Assert.True(IsValid(new ConsumerOptions { Enabled = true, QueueName = "q", FullyQualifiedNamespace = "ns.servicebus.windows.net" }));
        Assert.True(IsValid(new ConsumerOptions { Enabled = true, QueueName = "q", ConnectionString = "Endpoint=sb://x/" }));
    }
    [Theory]
    [InlineData(0, 5)]
    [InlineData(4, 0)]
    public void Limits_AreValidated(int concurrent, int deliveries) =>
        Assert.False(IsValid(new ConsumerOptions { MaxConcurrentCalls = concurrent, MaxDeliveryCount = deliveries }));
    [Fact]
    public void Defaults_LetARedeliveryArriveAfterTheReservationExpired()
    {
        var defaults = new ConsumerOptions();
        var serviceBusDefaultLock = TimeSpan.FromMinutes(1);
        Assert.True(defaults.ReservationLease < serviceBusDefaultLock * (defaults.MaxDeliveryCount - 1));
    }
    [Fact]
    public void TheReservationLease_MustBePositive() =>
        Assert.False(IsValid(new ConsumerOptions { ReservationLease = TimeSpan.Zero }));
    [Fact]
    public void Disabled_RegistersNoWorker()
    {
        var services = new ServiceCollection().AddAccountEventConsumer(Config(("Consumer:Enabled", "false")));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(HandleAccountEventUseCase));
    }
    [Fact]
    public void Enabled_RegistersTheWorkerTheUseCaseAndTheDefaultProjection()
    {
        var services = new ServiceCollection().AddAccountEventConsumer(Config(("Consumer:Enabled", "true"), ("Consumer:QueueName", "q"), ("Consumer:ConnectionString", "Endpoint=sb://x/")));
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ServiceBusConsumerService));
        Assert.Contains(services, d => d.ServiceType == typeof(HandleAccountEventUseCase));
        Assert.Contains(services, d => d.ServiceType == typeof(IAccountProjectionStore) && d.ImplementationType == typeof(LogOnlyAccountProjectionStore));
    }
    [Fact]
    public void Registration_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => ConsumerServiceCollectionExtensions.AddAccountEventConsumer(null!, Config()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddAccountEventConsumer(null!));
    }
    [Fact]
    public async Task LogOnlyProjection_CompletesAndRejectsNull()
    {
        var store = new LogOnlyAccountProjectionStore(NullLogger<LogOnlyAccountProjectionStore>.Instance);
        await store.ProjectAsync(new IncomingAccountEvent("m", AccountEventTypes.Created, "a", TestData.Now, "1.0"), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.ProjectAsync(null!, TestContext.Current.CancellationToken));
    }
}
