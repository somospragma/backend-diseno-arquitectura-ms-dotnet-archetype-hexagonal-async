using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.TestSupport;
namespace Pragma.Accounts.Tests.Infrastructure;
/// <summary>De-duplication of consumed messages, backed by the idempotency table (no schema change).</summary>
public sealed class ProcessedMessageStoreTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private SqliteDb _db = null!;
    public async ValueTask InitializeAsync() => _db = await SqliteDb.CreateAsync(_ct);
    public async ValueTask DisposeAsync() => await _db.DisposeAsync();
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private EfProcessedMessageStore Store(AccountsDbContext? context = null) =>
        new(context ?? _db.Context, Idempotency(context), _clock);
    private EfIdempotencyStore Idempotency(AccountsDbContext? context = null) =>
        new(context ?? _db.Context, Options.Create(new PersistenceOptions()), _clock);
    [Fact]
    public async Task TryBegin_IsExclusivePerMessageId_WhileTheLeaseLasts()
    {
        await using var other = _db.NewContext();
        Assert.Equal(MessageReservation.Reserved, await Store().TryBeginAsync("msg-1", Lease, _ct));
        _clock.Advance(Lease - TimeSpan.FromSeconds(1));
        Assert.Equal(MessageReservation.InProgress, await Store(other).TryBeginAsync("msg-1", Lease, _ct));
        Assert.Equal(MessageReservation.Reserved, await Store(other).TryBeginAsync("msg-2", Lease, _ct));
    }
    [Fact]
    public async Task AnExpiredReservation_IsTakenOverByOnlyOneCaller()
    {
        await using var other = _db.NewContext();
        await Store().TryBeginAsync("msg-3", Lease, _ct);
        _clock.Advance(Lease);
        Assert.Equal(MessageReservation.Reserved, await Store(other).TryBeginAsync("msg-3", Lease, _ct));
        Assert.Equal(MessageReservation.InProgress, await Store().TryBeginAsync("msg-3", Lease, _ct));
    }
    [Fact]
    public async Task ACompletedMessage_StaysProcessed_AfterTheLeaseAndALateRelease()
    {
        var store = Store();
        await store.TryBeginAsync("msg-4", Lease, _ct);
        await store.CompleteAsync("msg-4", _ct);
        _clock.Advance(Lease + Lease);
        await store.ReleaseAsync("msg-4", _ct);
        Assert.Equal(MessageReservation.AlreadyProcessed, await store.TryBeginAsync("msg-4", Lease, _ct));
    }
    [Fact]
    public async Task Release_AllowsTheMessageToBeReservedAgain()
    {
        var store = Store();
        await store.TryBeginAsync("msg-5", Lease, _ct);
        await store.ReleaseAsync("msg-5", _ct);
        Assert.Equal(MessageReservation.Reserved, await store.TryBeginAsync("msg-5", Lease, _ct));
    }
    [Fact]
    public async Task Reservations_UseTheConsumerOwner_SoTheyNeverCollideWithCallerKeys()
    {
        await Store().TryBeginAsync("shared-key", Lease, _ct);
        var idempotency = Idempotency();
        Assert.True(await idempotency.TryReserveAsync(TestData.OwnerId, "shared-key", "hash", _ct));
        Assert.NotNull(await idempotency.FindAsync(EfProcessedMessageStore.Owner, "shared-key", _ct));
    }
}
/// <summary>Persistence:Provider selects the account repository (Postgres or, with the cosmos profile, Cosmos).</summary>
public sealed class PersistenceProviderOptionTests
{
    private static bool IsValid(PersistenceOptions options) =>
        Validator.TryValidateObject(options, new ValidationContext(options), [], validateAllProperties: true);
    [Fact]
    public void Provider_DefaultsToPostgres() => Assert.Equal("Postgres", new PersistenceOptions().Provider);
    [Theory]
    [InlineData("Postgres", true)]
    [InlineData("Cosmos", true)]
    [InlineData("Mongo", false)]
    [InlineData("postgres", false)]
    public void Provider_AcceptsOnlyPostgresOrCosmos(string provider, bool expected) =>
        Assert.Equal(expected, IsValid(new PersistenceOptions { Provider = provider }));
}
/// <summary>The wire contract of the published event is built from the domain events only in the adapter.</summary>
public sealed class AccountEventMapperTests
{
    [Fact]
    public void ToMessage_CopiesTheDomainEventToTheV1Contract()
    {
        var message = AccountEventMapper.ToMessage(new Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.AccountDeleted("evt-9", "acc-9", TestData.Now));
        Assert.Equal(new AccountEvent("acc-9", "evt-9", "ACCOUNT_DELETED", TestData.Now), message);
        Assert.Equal("1.0", message.SchemaVersion);
    }
}
