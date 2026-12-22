using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Persistence;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Infrastructure;

/// <summary>Account gateway against SQLite in memory (same EF model as PostgreSQL).</summary>
public sealed class EfAccountRepositoryTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private SqliteDb _db = null!;
    private EfAccountRepository _gateway = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await SqliteDb.CreateAsync(_ct);
        _gateway = new EfAccountRepository(_db.Context);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private static Account Opened(string id, string holder = "Ana Perez", string ownerId = TestData.OwnerId, string type = "SAVINGS")
    {
        var account = Account.Open(AccountId.Of(id), new NewAccount(holder, "ana.perez@example.com", type, 100m), ownerId, TestData.Now);
        return account;
    }

    [Fact]
    public async Task Save_New_InsertsAtVersionOne_AndFinds()
    {
        var saved = await _gateway.AddAsync(Opened("acc-1"), _ct);

        Assert.Equal(TestData.Rev(1), saved.Revision);
        var found = await _gateway.FindByIdAsync("acc-1", _ct);
        Assert.NotNull(found);
        Assert.Equal(TestData.Rev(1), found.Revision);
        Assert.Equal("ana.perez@example.com", found.Value.Email.Value);
        Assert.Equal(100m, found.Value.Balance.Amount);
        Assert.Equal(TestData.OwnerId, found.Value.OwnerId);
        Assert.True(await _gateway.ExistsByIdAsync("acc-1", _ct));
    }

    [Fact]
    public async Task Save_Existing_UpdatesAndIncrementsVersion()
    {
        var first = await _gateway.AddAsync(Opened("acc-1"), _ct);
        first.Value.Apply(new AccountPatch(HolderName: "Otro"), TestData.Now);

        var second = await _gateway.UpdateAsync(first.Value, first.Revision, _ct);

        Assert.Equal(TestData.Rev(2), second.Revision);
        Assert.Equal("Otro", (await _gateway.FindByIdAsync("acc-1", _ct))!.Value.HolderName);
    }

    [Fact]
    public async Task Save_WithStaleVersion_ThrowsConcurrencyException_AndKeepsTheWinner()
    {
        var created = await _gateway.AddAsync(Opened("acc-1"), _ct);
        await using var other = _db.NewContext();
        var loadedByOther = (await new EfAccountRepository(other).FindByIdAsync("acc-1", _ct))!;
        loadedByOther.Value.Apply(new AccountPatch(HolderName: "Winner"), TestData.Now);
        await new EfAccountRepository(other).UpdateAsync(loadedByOther.Value, loadedByOther.Revision, _ct);

        created.Value.Apply(new AccountPatch(HolderName: "Loser"), TestData.Now);
        var ex = await Assert.ThrowsAsync<ConcurrencyException>(() => _gateway.UpdateAsync(created.Value, created.Revision, _ct));

        Assert.Equal(ErrorCatalog.PreconditionFailed, ex.Error);
        await using var verify = _db.NewContext();
        Assert.Equal("Winner", (await new EfAccountRepository(verify).FindByIdAsync("acc-1", _ct))!.Value.HolderName);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("not-a-revision")]
    public async Task Update_WithARevisionThatDoesNotMatch_ThrowsConcurrencyException(string revision)
    {
        var created = await _gateway.AddAsync(Opened("acc-1"), _ct);

        await Assert.ThrowsAsync<ConcurrencyException>(() => _gateway.UpdateAsync(created.Value, new Revision(revision), _ct));
    }

    [Fact]
    public async Task Update_OfAnUnknownAccount_ThrowsConcurrencyException() =>
        await Assert.ThrowsAsync<ConcurrencyException>(() => _gateway.UpdateAsync(Opened("ghost"), TestData.Rev(1), _ct));

    [Fact]
    public async Task FindById_Missing_ReturnsNull() => Assert.Null(await _gateway.FindByIdAsync("missing", _ct));

    [Fact]
    public async Task SoftDelete_HidesTheAccountFromEveryQuery_ButKeepsTheRow()
    {
        var saved = await _gateway.AddAsync(Opened("acc-1"), _ct);
        saved.Value.Delete(TestData.Now);

        await _gateway.UpdateAsync(saved.Value, saved.Revision, _ct);

        Assert.Null(await _gateway.FindByIdAsync("acc-1", _ct));
        Assert.False(await _gateway.ExistsByIdAsync("acc-1", _ct));
        Assert.Empty((await _gateway.SearchAsync(new AccountSearchCriteria(), null, 10, _ct)).Items);
        var row = await _db.Context.Accounts.IgnoreQueryFilters().AsNoTracking().SingleAsync(_ct);
        Assert.Equal(TestData.Now, row.DeletedAt);
    }

    [Fact]
    public async Task Search_ReturnsKeysetPagesInOrder_WithNextCursor()
    {
        foreach (var id in new[] { "c", "a", "e", "b", "d" })
        {
            await _gateway.AddAsync(Opened(id), _ct);
        }

        var first = await _gateway.SearchAsync(new AccountSearchCriteria(), null, 2, _ct);
        var second = await _gateway.SearchAsync(new AccountSearchCriteria(), first.NextCursor, 2, _ct);
        var third = await _gateway.SearchAsync(new AccountSearchCriteria(), second.NextCursor, 2, _ct);

        Assert.Equal(["a", "b"], first.Items.Select(a => a.Id.Value));
        Assert.Equal("b", first.NextCursor);
        Assert.Equal(["c", "d"], second.Items.Select(a => a.Id.Value));
        Assert.Equal(["e"], third.Items.Select(a => a.Id.Value));
        Assert.Null(third.NextCursor);
    }

    [Fact]
    public async Task Search_FiltersByEveryCriterion()
    {
        var blocked = Opened("b1");
        blocked.Apply(new AccountPatch(Status: AccountStatusCodes.Blocked), TestData.Now);
        foreach (var account in new[]
                 {
                     Opened("a1"), blocked, Opened("c1", type: "CHECKING"), Opened("o1", holder: "Carlos Ruiz"),
                     Opened("x1", ownerId: TestData.OtherOwnerId),
                 })
        {
            await _gateway.AddAsync(account, _ct);
        }

        async Task<string[]> Ids(AccountSearchCriteria criteria) =>
            [.. (await _gateway.SearchAsync(criteria, null, 10, _ct)).Items.Select(a => a.Id.Value)];

        Assert.Equal(["b1"], await Ids(new AccountSearchCriteria(Status: AccountStatusCodes.Blocked)));
        Assert.Equal(["c1"], await Ids(new AccountSearchCriteria(AccountType: "CHECKING")));
        Assert.Equal(["o1"], await Ids(new AccountSearchCriteria(HolderName: "Carlos")));
        Assert.Equal(["x1"], await Ids(new AccountSearchCriteria(OwnerId: TestData.OtherOwnerId)));
        Assert.Equal(5, (await Ids(new AccountSearchCriteria())).Length);
    }

    [Theory]
    [InlineData("100%")]
    [InlineData("a_b")]
    [InlineData("back\\slash")]
    public async Task Search_ByHolderName_TreatsWildcardsAsLiterals(string holderName)
    {
        await _gateway.AddAsync(Opened("lit", holder: holderName), _ct);
        await _gateway.AddAsync(Opened("other", holder: "Plain Name"), _ct);

        var page = await _gateway.SearchAsync(new AccountSearchCriteria(HolderName: holderName), null, 10, _ct);

        Assert.Equal(["lit"], page.Items.Select(a => a.Id.Value));
    }

    [Fact]
    public async Task ListingTwentyAccounts_RunsASingleQuery_NoNPlusOne()
    {
        for (var i = 0; i < 20; i++)
        {
            await _gateway.AddAsync(Opened($"acc-{i:00}"), _ct);
        }

        _db.ResetQueryCount();
        var page = await _gateway.SearchAsync(new AccountSearchCriteria(OwnerId: TestData.OwnerId), null, 20, _ct);

        Assert.Equal(20, page.Items.Count);
        Assert.Equal(1, _db.QueryCount);
        _db.ResetQueryCount();
        await _gateway.FindByIdAsync("acc-01", _ct);
        Assert.Equal(1, _db.QueryCount);
    }

    [Fact]
    public async Task DatabaseFailures_AreTranslatedToTechnicalExceptions()
    {
        // Closing the shared in-memory connection discards the database: the next query fails like a dependency outage.
        await _db.Context.Database.GetDbConnection().CloseAsync();

        var ex = await Assert.ThrowsAsync<TechnicalException>(() => _gateway.FindByIdAsync("acc-1", _ct));

        Assert.Equal(ErrorCatalog.DatabaseUnavailable, ex.Error);
        await Assert.ThrowsAsync<TechnicalException>(() => _gateway.ExistsByIdAsync("acc-1", _ct));
        await Assert.ThrowsAsync<TechnicalException>(() => _gateway.SearchAsync(new AccountSearchCriteria(), null, 1, _ct));
        await Assert.ThrowsAsync<TechnicalException>(() => _gateway.AddAsync(Opened("acc-1"), _ct));
    }

    [Fact]
    public async Task Save_RejectsNull() => await Assert.ThrowsAsync<ArgumentNullException>(() => _gateway.AddAsync(null!, _ct));
}

public sealed class UnitOfWorkAndOutboxTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private SqliteDb _db = null!;

    public async ValueTask InitializeAsync() => _db = await SqliteDb.CreateAsync(_ct);

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private static AccountOpened Event(string id = "evt-1") => new(id, "acc-1", TestData.Now);

    private static Account Opened() =>
        Account.Open(AccountId.Of("acc-1"), TestData.NewAccount(), TestData.OwnerId, TestData.Now);

    [Fact]
    public async Task Commit_PersistsAccountAndOutboxEventTogether()
    {
        var uow = new EfUnitOfWork(_db.Context);
        var gateway = new EfAccountRepository(_db.Context);
        var publisher = new OutboxEventPublisher(_db.Context);

        await uow.ExecuteAsync(async ct =>
        {
            await gateway.AddAsync(Opened(), ct);
            await publisher.PublishAsync(Event(), ct);
            return true;
        }, _ct);

        await using var verify = _db.NewContext();
        Assert.True(await verify.Accounts.AnyAsync(_ct));
        var row = await verify.OutboxMessages.SingleAsync(_ct);
        Assert.Equal(OutboxStatus.Pending, row.Status);
        Assert.Equal(AccountEventTypes.Created, row.EventType);
    }

    [Fact]
    public async Task Failure_RollsBackBothTheAccountAndTheOutboxEvent()
    {
        var uow = new EfUnitOfWork(_db.Context);
        var gateway = new EfAccountRepository(_db.Context);
        var publisher = new OutboxEventPublisher(_db.Context);

        await Assert.ThrowsAsync<InvalidOperationException>(() => uow.ExecuteAsync<bool>(async ct =>
        {
            await gateway.AddAsync(Opened(), ct);
            await publisher.PublishAsync(Event(), ct);
            throw new InvalidOperationException("boom after both writes");
        }, _ct));

        await using var verify = _db.NewContext();
        Assert.False(await verify.Accounts.AnyAsync(_ct));
        Assert.False(await verify.OutboxMessages.AnyAsync(_ct));
    }

    [Fact]
    public async Task Publisher_StoresVersionedJsonPayload_AndTheCorrelationIdFromTheActivity()
    {
        using var activity = new Activity("test").Start();
        activity.SetBaggage("correlationId", "corr-123");

        await new OutboxEventPublisher(_db.Context).PublishAsync(Event(), _ct);

        var row = await _db.Context.OutboxMessages.AsNoTracking().SingleAsync(_ct);
        Assert.Equal("corr-123", row.CorrelationId);
        using var payload = JsonDocument.Parse(row.Payload);
        Assert.Equal("1.0", payload.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal("acc-1", payload.RootElement.GetProperty("accountId").GetString());
        Assert.Equal(AccountEventTypes.Created, payload.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Store_FetchesOnlyDuePendingEntries_OldestFirst()
    {
        var publisher = new OutboxEventPublisher(_db.Context);
        await publisher.PublishAsync(new AccountUpdated("evt-2", "a", TestData.Now.AddMinutes(1)), _ct);
        await publisher.PublishAsync(new AccountOpened("evt-1", "a", TestData.Now), _ct);
        await publisher.PublishAsync(new AccountOpened("evt-future", "a", TestData.Now.AddHours(1)), _ct);
        var store = new EfOutboxStore(_db.Context);

        var due = await store.FetchDueAsync(10, TestData.Now.AddMinutes(5), _ct);

        Assert.Equal(["evt-1", "evt-2"], due.Select(e => e.Id));
        Assert.Equal(TestData.Now, due[0].OccurredAt);
        Assert.Single(await store.FetchDueAsync(1, TestData.Now.AddMinutes(5), _ct));
    }

    [Fact]
    public async Task Store_TracksSentRetryAndDeadLetterTransitions()
    {
        var publisher = new OutboxEventPublisher(_db.Context);
        foreach (var id in new[] { "sent", "retry", "dead" })
        {
            await publisher.PublishAsync(Event(id), _ct);
        }

        var store = new EfOutboxStore(_db.Context);
        await store.MarkSentAsync("sent", _clock.GetUtcNow(), _ct);
        await store.MarkRetryAsync("retry", 2, TestData.Now.AddMinutes(10), "temporary", _ct);
        await store.MarkDeadLetteredAsync("dead", 8, "gave up", _ct);

        await using var verify = _db.NewContext();
        var rows = await verify.OutboxMessages.AsNoTracking().ToDictionaryAsync(m => m.Id, _ct);
        Assert.Equal(OutboxStatus.Sent, rows["sent"].Status);
        Assert.NotNull(rows["sent"].ProcessedAt);
        Assert.Equal(OutboxStatus.Pending, rows["retry"].Status);
        Assert.Equal(2, rows["retry"].Attempts);
        Assert.Equal("temporary", rows["retry"].LastError);
        Assert.Equal(OutboxStatus.DeadLettered, rows["dead"].Status);
        Assert.Equal("gave up", rows["dead"].LastError);
        Assert.Empty(await store.FetchDueAsync(10, TestData.Now.AddMinutes(5), _ct));
        Assert.Single(await store.FetchDueAsync(10, TestData.Now.AddMinutes(11), _ct));
    }

    [Fact]
    public async Task Publisher_RejectsNull() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() => new OutboxEventPublisher(_db.Context).PublishAsync(null!, _ct));
}

public sealed class IdempotencyStoreTests : IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private SqliteDb _db = null!;

    public async ValueTask InitializeAsync() => _db = await SqliteDb.CreateAsync(_ct);

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private EfIdempotencyStore Store(AccountsDbContext? context = null) =>
        new(context ?? _db.Context, Options.Create(new PersistenceOptions { IdempotencyTtl = TimeSpan.FromHours(1) }), _clock);

    [Fact]
    public async Task Reserve_IsExclusive_TheSecondCallerLosesTheRace()
    {
        await using var other = _db.NewContext();

        var first = await Store().TryReserveAsync("owner", "key-1", "hash-a", _ct);
        var second = await Store(other).TryReserveAsync("owner", "key-1", "hash-a", _ct);
        var differentOwner = await Store(other).TryReserveAsync("owner-2", "key-1", "hash-a", _ct);

        Assert.True(first);
        Assert.False(second);
        Assert.True(differentOwner);
    }

    [Fact]
    public async Task FullLifecycle_ReserveCompleteFindRelease()
    {
        var store = Store();
        await store.TryReserveAsync("owner", "key-1", "hash-a", _ct);

        var pending = await store.FindAsync("owner", "key-1", _ct);
        await store.CompleteAsync("owner", "key-1", 201, """{"id":"a"}""", "/api/v1/accounts/a", _ct);
        var completed = await store.FindAsync("owner", "key-1", _ct);
        await store.ReleaseAsync("owner", "key-1", _ct);

        Assert.Null(pending!.StatusCode);
        Assert.Equal("hash-a", pending.RequestHash);
        Assert.Equal(201, completed!.StatusCode);
        Assert.Equal("""{"id":"a"}""", completed.ResponseBody);
        Assert.Equal("/api/v1/accounts/a", completed.Location);
        Assert.Null(await store.FindAsync("owner", "key-1", _ct));
        Assert.Null(await store.FindAsync("owner", "missing", _ct));
    }

    [Fact]
    public async Task ExpiredReservation_IsInvisible_AndTheKeyCanBeReused()
    {
        var store = Store();
        await store.TryReserveAsync("owner", "key-1", "hash-a", _ct);

        _clock.Advance(TimeSpan.FromHours(2));

        Assert.Null(await store.FindAsync("owner", "key-1", _ct));
        Assert.True(await store.TryReserveAsync("owner", "key-1", "hash-b", _ct));
        Assert.Equal("hash-b", (await store.FindAsync("owner", "key-1", _ct))!.RequestHash);
    }
}

public sealed class DbGuardTests
{
    [Fact]
    public async Task ConcurrencyConflict_BecomesConcurrencyException() =>
        await Assert.ThrowsAsync<ConcurrencyException>(() =>
            DbGuard.RunAsync<int>(() => throw new DbUpdateConcurrencyException("conflict")));

    [Fact]
    public async Task TimeoutAndUpdateFailures_BecomeTechnicalException()
    {
        var timeout = await Assert.ThrowsAsync<TechnicalException>(() => DbGuard.RunAsync<int>(() => throw new TimeoutException("slow")));
        var update = await Assert.ThrowsAsync<TechnicalException>(() => DbGuard.RunVoidAsync(() => throw new DbUpdateException("fail")));

        Assert.Equal(ErrorCatalog.DatabaseUnavailable, timeout.Error);
        Assert.Equal(ErrorCatalog.DatabaseUnavailable, update.Error);
        Assert.IsType<TimeoutException>(timeout.InnerException);
    }

    [Fact]
    public async Task OtherExceptions_AreNotSwallowed() =>
        await Assert.ThrowsAsync<ArgumentException>(() => DbGuard.RunAsync<int>(() => throw new ArgumentException("bug")));
}

public sealed class SchemaConventionTests
{
    private static readonly System.Text.RegularExpressions.Regex SnakeCase = new("^[a-z][a-z0-9]*(_[a-z0-9]+)*$", System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static AccountsDbContext NpgsqlContext() =>
        new(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql("Host=schema-lint;Database=none").Options);

    /// <summary>Schema lint: every table, column, key and index of the PostgreSQL model is explicit snake_case.</summary>
    [Fact]
    public void EveryDatabaseObjectName_IsSnakeCase()
    {
        using var db = NpgsqlContext();
        var names = new List<(string Kind, string Name)>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            names.Add(("table", entity.GetTableName()!));
            names.AddRange(entity.GetProperties().Select(p => ("column", p.GetColumnName(table)!)));
            names.AddRange(entity.GetKeys().Select(k => ("key", k.GetName()!)));
            names.AddRange(entity.GetIndexes().Select(i => ("index", i.GetDatabaseName()!)));
        }

        var offending = names.Where(n => !SnakeCase.IsMatch(n.Name)).ToList();

        Assert.NotEmpty(names);
        Assert.Empty(offending);
        Assert.All(names.Where(n => n.Kind == "index"), n => Assert.StartsWith("ix_", n.Name, StringComparison.Ordinal));
        Assert.All(names.Where(n => n.Kind == "key"), n => Assert.StartsWith("pk_", n.Name, StringComparison.Ordinal));
    }

    /// <summary>A model change without its migration breaks this test: migrations are always committed with the model.</summary>
    [Fact]
    public void ModelMatchesTheLatestMigration_NoPendingChanges()
    {
        using var db = NpgsqlContext();

        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void IndexesCoverTheRealFilters()
    {
        using var db = NpgsqlContext();
        var indexes = db.Model.FindEntityType(typeof(AccountEntity))!.GetIndexes()
            .Select(i => i.GetDatabaseName()!).ToList();

        Assert.Contains("ix_accounts_owner_id_id", indexes);
        Assert.Contains("ix_accounts_status_id", indexes);
        Assert.Contains("ix_accounts_account_type_id", indexes);
        Assert.Contains("ix_accounts_holder_name_trgm", indexes);
    }

    [Fact]
    public void AccountsAreSoftDeleted_ThroughAGlobalQueryFilter()
    {
        using var db = NpgsqlContext();

        Assert.NotEmpty(db.Model.FindEntityType(typeof(AccountEntity))!.GetDeclaredQueryFilters());
    }
}

public sealed class PersistenceRegistrationTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void MissingConnectionString_FailsFast() =>
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPostgresPersistence(Config([])));

    [Fact]
    public void InvalidOptions_FailValidationOnStart()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(Config(new()
        {
            ["ConnectionStrings:Accounts"] = "Host=h;Database=d",
            ["Persistence:MaxPoolSize"] = "0",
        }));
        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);
    }

    [Fact]
    public void MinimumPoolLargerThanMaximum_IsRejected()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(Config(new()
        {
            ["ConnectionStrings:Accounts"] = "Host=h;Database=d",
            ["Persistence:MaxPoolSize"] = "5",
            ["Persistence:MinPoolSize"] = "10",
        }));
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);
        Assert.Contains("MinPoolSize", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConnectionString_CarriesPoolAndTimeoutSettings()
    {
        var settings = new PersistenceOptions { MaxPoolSize = 33, MinPoolSize = 3, CommandTimeoutSeconds = 12, ConnectionTimeoutSeconds = 7 };

        var built = new Npgsql.NpgsqlConnectionStringBuilder(
            PersistenceServiceCollectionExtensions.BuildConnectionString("Host=h;Database=d;Username=u", settings));

        Assert.Equal(33, built.MaxPoolSize);
        Assert.Equal(3, built.MinPoolSize);
        Assert.Equal(12, built.CommandTimeout);
        Assert.Equal(7, built.Timeout);
    }

    [Fact]
    public void Registers_AllPortsAndTheDbContextPool()
    {
        var services = new ServiceCollection();
        services.AddPostgresPersistence(Config(new() { ["ConnectionStrings:Accounts"] = "Host=h;Database=d" }));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<EfAccountRepository>(scope.ServiceProvider.GetRequiredService<IAccountRepository>());
        Assert.IsType<EfUnitOfWork>(scope.ServiceProvider.GetRequiredService<IUnitOfWork>());
        Assert.IsType<OutboxEventPublisher>(scope.ServiceProvider.GetRequiredService<IEventPublisher>());
        Assert.IsType<EfOutboxStore>(scope.ServiceProvider.GetRequiredService<IOutboxStore>());
        Assert.IsType<EfIdempotencyStore>(scope.ServiceProvider.GetRequiredService<IIdempotencyStore>());
        Assert.IsType<EfProcessedMessageStore>(scope.ServiceProvider.GetRequiredService<IProcessedMessageStore>());
    }

    [Fact]
    public void DesignTimeFactory_CreatesAContext()
    {
        using var db = new AccountsDbContextDesignTimeFactory().CreateDbContext([]);

        Assert.NotNull(db.Model.FindEntityType(typeof(AccountEntity)));
    }
}
