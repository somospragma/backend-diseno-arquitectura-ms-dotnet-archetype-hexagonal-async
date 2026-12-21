using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
    private EfProcessedMessageStore Store(AccountsDbContext? context = null) =>
        new(new EfIdempotencyStore(context ?? _db.Context, Options.Create(new PersistenceOptions()), _clock));
    [Fact]
    public async Task TryMark_IsExclusivePerMessageId()
    {
        await using var other = _db.NewContext();
        Assert.True(await Store().TryMarkProcessedAsync("msg-1", _ct));
        Assert.False(await Store(other).TryMarkProcessedAsync("msg-1", _ct));
        Assert.True(await Store(other).TryMarkProcessedAsync("msg-2", _ct));
    }
    [Fact]
    public async Task Unmark_AllowsTheMessageToBeProcessedAgain()
    {
        var store = Store();
        Assert.True(await store.TryMarkProcessedAsync("msg-3", _ct));
        await store.UnmarkAsync("msg-3", _ct);
        Assert.True(await store.TryMarkProcessedAsync("msg-3", _ct));
    }
    [Fact]
    public async Task Marks_UseTheConsumerOwner_SoTheyNeverCollideWithCallerKeys()
    {
        await Store().TryMarkProcessedAsync("shared-key", _ct);
        var idempotency = new EfIdempotencyStore(_db.Context, Options.Create(new PersistenceOptions()), _clock);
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
