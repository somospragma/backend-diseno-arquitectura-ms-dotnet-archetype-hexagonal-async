using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Tests.Integration;

/// <summary>
/// The persistence adapter against a real PostgreSQL: the versioned migrations are applied (not EnsureCreated),
/// so the committed schema, the partial/trigram indexes and the constraints are what is actually tested.
/// </summary>
public sealed class PostgresIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private ServiceProvider _provider = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(ContainerTests.Skip, ContainerTests.SkipReason);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresPersistence(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Accounts"] = postgres.ConnectionString,
            ["Persistence:MinPoolSize"] = "0",
        }).Build());
        _provider = services.BuildServiceProvider();
        await _provider.MigratePersistenceAsync(_ct);
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE accounts, outbox_messages, idempotency_keys", _ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    private static Account Opened(string id, string holder = "Ana Perez", string owner = TestData.OwnerId, string type = "SAVINGS") =>
        Account.Open(AccountId.Of(id), new NewAccount(holder, "ana.perez@example.com", type, 100m), owner, TestData.Now);

    private AsyncServiceScope Scope() => _provider.CreateAsyncScope();

    [Fact]
    public async Task Migrations_CreateTheDocumentedSchema_WithExplicitIndexNames()
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();

        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(_ct));

        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync(_ct);
        await using var command = new NpgsqlCommand("SELECT indexname FROM pg_indexes WHERE schemaname = 'public'", connection);
        var indexes = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(_ct))
        {
            while (await reader.ReadAsync(_ct))
            {
                indexes.Add(reader.GetString(0));
            }
        }

        Assert.Contains("pk_accounts", indexes);
        Assert.Contains("ix_accounts_owner_id_id", indexes);
        Assert.Contains("ix_accounts_status_id", indexes);
        Assert.Contains("ix_accounts_account_type_id", indexes);
        Assert.Contains("ix_accounts_holder_name_trgm", indexes);
        Assert.Contains("pk_idempotency_keys", indexes);
    }

    [Fact]
    public async Task Gateway_RoundTripsAnAccount_AndKeepsTheVersionToken()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();

        var saved = await gateway.AddAsync(Opened("pg-1"), _ct);
        saved.Value.Apply(new AccountPatch(HolderName: "Renamed"), TestData.Now);
        var updated = await gateway.UpdateAsync(saved.Value, saved.Revision, _ct);
        var found = await gateway.FindByIdAsync("pg-1", _ct);

        Assert.Equal(TestData.Rev(1), saved.Revision);
        Assert.Equal(TestData.Rev(2), updated.Revision);
        Assert.Equal("Renamed", found!.Value.HolderName);
        Assert.Equal(100m, found.Value.Balance.Amount);
    }

    [Fact]
    public async Task Gateway_SecondWriterWithAStaleVersion_GetsAConcurrencyException()
    {
        await using var first = Scope();
        await using var second = Scope();
        var gatewayA = first.ServiceProvider.GetRequiredService<IAccountRepository>();
        var gatewayB = second.ServiceProvider.GetRequiredService<IAccountRepository>();
        await gatewayA.AddAsync(Opened("pg-2"), _ct);

        var a = (await gatewayA.FindByIdAsync("pg-2", _ct))!;
        var b = (await gatewayB.FindByIdAsync("pg-2", _ct))!;
        a.Value.Apply(new AccountPatch(HolderName: "Winner"), TestData.Now);
        b.Value.Apply(new AccountPatch(HolderName: "Loser"), TestData.Now);
        await gatewayA.UpdateAsync(a.Value, a.Revision, _ct);

        await Assert.ThrowsAsync<ConcurrencyException>(() => gatewayB.UpdateAsync(b.Value, b.Revision, _ct));
        await using var verify = Scope();
        Assert.Equal("Winner", (await verify.ServiceProvider.GetRequiredService<IAccountRepository>().FindByIdAsync("pg-2", _ct))!.Value.HolderName);
    }

    [Fact]
    public async Task SoftDelete_KeepsTheRow_ButHidesItFromEveryQuery()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        var account = await gateway.AddAsync(Opened("pg-3"), _ct);
        account.Value.Delete(TestData.Now);
        await gateway.UpdateAsync(account.Value, account.Revision, _ct);

        Assert.Null(await gateway.FindByIdAsync("pg-3", _ct));
        Assert.Empty((await gateway.SearchAsync(new AccountSearchCriteria(), null, 10, _ct)).Items);
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Equal(1, await db.Accounts.IgnoreQueryFilters().CountAsync(a => a.Id == "pg-3", _ct));
    }

    [Fact]
    public async Task Search_PaginatesByCursor_AndFiltersByHolderNameWithTheTrigramIndex()
    {
        await using var scope = Scope();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        foreach (var (id, holder) in new[] { ("c", "Carlos Ruiz"), ("a", "Ana Perez"), ("e", "Elena Gomez"), ("b", "Beatriz Lopez"), ("d", "100% Real_Name") })
        {
            await gateway.AddAsync(Opened(id, holder), _ct);
        }

        var first = await gateway.SearchAsync(new AccountSearchCriteria(), null, 2, _ct);
        var second = await gateway.SearchAsync(new AccountSearchCriteria(), first.NextCursor, 2, _ct);
        var third = await gateway.SearchAsync(new AccountSearchCriteria(), second.NextCursor, 2, _ct);
        var byName = await gateway.SearchAsync(new AccountSearchCriteria(HolderName: "Lopez"), null, 10, _ct);
        var wildcards = await gateway.SearchAsync(new AccountSearchCriteria(HolderName: "100%"), null, 10, _ct);

        Assert.Equal(["a", "b"], first.Items.Select(a => a.Id.Value));
        Assert.Equal(["c", "d"], second.Items.Select(a => a.Id.Value));
        Assert.Equal(["e"], third.Items.Select(a => a.Id.Value));
        Assert.Null(third.NextCursor);
        Assert.Equal(["b"], byName.Items.Select(a => a.Id.Value));
        Assert.Equal(["d"], wildcards.Items.Select(a => a.Id.Value));
    }

    [Fact]
    public async Task UnitOfWork_RollsBackTheAccountAndTheOutboxEventTogether()
    {
        await using var scope = Scope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync<bool>(async ct =>
        {
            await gateway.AddAsync(Opened("pg-4"), ct);
            await publisher.PublishAsync(new AccountOpened("evt-rollback", "pg-4", TestData.Now), ct);
            throw new InvalidOperationException("boom");
        }, _ct));

        await using var verify = Scope();
        var db = verify.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.False(await db.Accounts.AnyAsync(_ct));
        Assert.False(await db.OutboxMessages.AnyAsync(_ct));
    }

    [Fact]
    public async Task UnitOfWork_Commit_PersistsBothAndTheDispatcherCanFetchTheEvent()
    {
        await using (var scope = Scope())
        {
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var gateway = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
            var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
            await uow.ExecuteAsync(async ct =>
            {
                await gateway.AddAsync(Opened("pg-5"), ct);
                await publisher.PublishAsync(new AccountOpened("evt-commit", "pg-5", TimeProvider.System.GetUtcNow()), ct);
                return true;
            }, _ct);
        }

        await using var dispatcher = Scope();
        var store = dispatcher.ServiceProvider.GetRequiredService<IOutboxStore>();
        var due = await store.FetchDueAsync(10, TimeProvider.System.GetUtcNow().AddMinutes(1), _ct);
        await store.MarkSentAsync("evt-commit", TimeProvider.System.GetUtcNow(), _ct);

        Assert.Equal(["evt-commit"], due.Select(e => e.Id));
        Assert.Empty(await store.FetchDueAsync(10, TimeProvider.System.GetUtcNow().AddMinutes(1), _ct));
    }

    [Fact]
    public async Task IdempotencyStore_ConcurrentReservations_ExactlyOneWins()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            await using var scope = Scope();
            var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
            return await store.TryReserveAsync(TestData.OwnerId, "key-race", "hash", _ct);
        }));

        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task ProcessedMessageStore_AnExpiredReservationIsTakenOver_AndACompletedOneIsNot()
    {
        await using var scope = Scope();
        var store = scope.ServiceProvider.GetRequiredService<IProcessedMessageStore>();
        var lease = TimeSpan.FromMinutes(2);

        Assert.Equal(MessageReservation.Reserved, await store.TryBeginAsync("msg-1", lease, _ct));
        Assert.Equal(MessageReservation.InProgress, await store.TryBeginAsync("msg-1", lease, _ct));

        // A zero lease means the reservation has already expired.
        Assert.Equal(MessageReservation.Reserved, await store.TryBeginAsync("msg-1", TimeSpan.Zero, _ct));

        await store.CompleteAsync("msg-1", _ct);
        await store.ReleaseAsync("msg-1", _ct);
        Assert.Equal(MessageReservation.AlreadyProcessed, await store.TryBeginAsync("msg-1", TimeSpan.Zero, _ct));
    }

    [Fact]
    public async Task IdempotencyStore_StoresAndReplaysTheFirstResponse()
    {
        await using var scope = Scope();
        var store = scope.ServiceProvider.GetRequiredService<IIdempotencyStore>();
        Assert.True(await store.TryReserveAsync(TestData.OwnerId, "key-1", "hash", _ct));
        await store.CompleteAsync(TestData.OwnerId, "key-1", 201, "{\"id\":\"x\"}", "/api/v1/accounts/x", _ct);

        var entry = await store.FindAsync(TestData.OwnerId, "key-1", _ct);

        Assert.Equal(201, entry!.StatusCode);
        Assert.Equal("/api/v1/accounts/x", entry.Location);
        Assert.False(await store.TryReserveAsync(TestData.OwnerId, "key-1", "hash", _ct));
    }

    [Fact]
    public async Task ReadinessCheck_IsHealthyAgainstTheRunningDatabase()
    {
        await using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.True(await db.Database.CanConnectAsync(_ct));
    }
}
