using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Infrastructure.Consumer;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Profiles.Consumer;

/// <summary>
/// An instance dies between reserving a message and projecting it: no catch and no finally of that instance runs.
/// The redelivery of the broker must still end up projecting the event. It uses the real persistence adapter.
/// </summary>
public sealed class ConsumerCrashRecoveryTests : IAsyncLifetime
{
    private const string Body = """{"accountId":"acc-1","eventId":"evt-1","type":"ACCOUNT_CREATED","occurredAt":"2026-01-15T10:00:00+00:00","schemaVersion":"1.0"}""";

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private readonly List<ServiceProvider> _instances = [];
    private SqliteDb _db = null!;

    public async ValueTask InitializeAsync() => _db = await SqliteDb.CreateAsync(_ct);

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in _instances)
        {
            await instance.DisposeAsync();
        }

        await _db.DisposeAsync();
    }

    /// <summary>One replica of the worker: its own services and DbContext on the shared database.</summary>
    private AccountEventMessageProcessor Instance(IAccountProjectionStore projection)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(Options.Create(new PersistenceOptions()));
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();
        services.AddScoped<IProcessedMessageStore, EfProcessedMessageStore>();
        services.AddSingleton(projection);
        services.AddScoped<HandleAccountEventUseCase>();
        var provider = services.BuildServiceProvider();
        _instances.Add(provider);
        return new AccountEventMessageProcessor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ConsumerOptions()),
            NullLogger<AccountEventMessageProcessor>.Instance);
    }

    private static ConsumedMessage Delivery(int count) => new("evt-1", Body, "corr-1", count);

    [Fact]
    public async Task AMessageWhoseInstanceDiedBeforeProjecting_IsNotLost()
    {
        var dying = new HangingProjectionStore();
        var abandonedByTheCrash = new RecordingSettlement();
        _ = Instance(dying).ProcessAsync(Delivery(1), abandonedByTheCrash, _ct);
        await dying.Entered.WaitAsync(TimeSpan.FromSeconds(10), _ct);

        var projection = new RecordingProjectionStore();
        var survivor = Instance(projection);
        var whileReserved = new RecordingSettlement();
        await survivor.ProcessAsync(Delivery(2), whileReserved, _ct);

        // Completing it here would delete from the broker an event that nobody projected.
        Assert.DoesNotContain("complete", whileReserved.Calls);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var afterTheReservation = new RecordingSettlement();
        await survivor.ProcessAsync(Delivery(3), afterTheReservation, _ct);

        Assert.Single(projection.Projected);
        Assert.Equal(["complete"], afterTheReservation.Calls);
    }

    private sealed class HangingProjectionStore : IAccountProjectionStore
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _never = new();

        public Task Entered => _entered.Task;

        public Task ProjectAsync(IncomingAccountEvent accountEvent, CancellationToken cancellationToken)
        {
            _entered.SetResult();
            return _never.Task;
        }
    }
}
