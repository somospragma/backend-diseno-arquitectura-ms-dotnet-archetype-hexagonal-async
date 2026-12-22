using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Cosmos;
namespace Pragma.Accounts.Tests.Profiles.Cosmos;
/// <summary>In-memory document store with Cosmos semantics: ETags, soft deleted documents hidden from queries, id ordering.</summary>
internal sealed class FakeDocumentStore : IAccountDocumentStore
{
    private readonly Dictionary<string, AccountDocument> _documents = new(StringComparer.Ordinal);
    private int _etagCounter;
    public AccountQuery? LastQuery { get; private set; }
    /// <summary>Runs just before a replace is applied: simulates another writer changing the document after our read.</summary>
    public Action<string>? BeforeReplace { get; set; }
    public Exception? FailWith { get; set; }
    public AccountDocument? Peek(string id) => _documents.GetValueOrDefault(id);
    public Task<AccountDocument?> ReadAsync(string id, CancellationToken cancellationToken)
    {
        ThrowIfFailing();
        return Task.FromResult<AccountDocument?>(_documents.TryGetValue(id, out var stored) ? Copy(stored) : null);
    }
    public Task CreateAsync(AccountDocument document, CancellationToken cancellationToken)
    {
        ThrowIfFailing();
        if (!_documents.TryAdd(document.Id, Stamp(Copy(document))))
        {
            throw new DocumentConflictException();
        }
        return Task.CompletedTask;
    }
    public Task ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken)
    {
        ThrowIfFailing();
        BeforeReplace?.Invoke(document.Id);
        if (!_documents.TryGetValue(document.Id, out var stored) || stored.ETag != etag)
        {
            throw new DocumentConflictException();
        }
        _documents[document.Id] = Stamp(Copy(document));
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<AccountDocument>> QueryAsync(AccountQuery query, CancellationToken cancellationToken)
    {
        ThrowIfFailing();
        LastQuery = query;
        var criteria = query.Criteria;
        IReadOnlyList<AccountDocument> result = _documents.Values
            .Where(d => d.DeletedAt is null)
            .Where(d => criteria.OwnerId is null || d.OwnerId == criteria.OwnerId)
            .Where(d => criteria.Status is null || d.Status == criteria.Status)
            .Where(d => criteria.AccountType is null || d.AccountType == criteria.AccountType)
            .Where(d => criteria.HolderName is null || d.HolderName.Contains(criteria.HolderName, StringComparison.Ordinal))
            .Where(d => query.AfterId is null || string.CompareOrdinal(d.Id, query.AfterId) > 0)
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .Take(query.Limit)
            .Select(Copy)
            .ToList();
        return Task.FromResult(result);
    }
    private void ThrowIfFailing()
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }
    }
    private AccountDocument Stamp(AccountDocument document)
    {
        document.ETag = $"etag-{++_etagCounter}";
        return document;
    }
    private static AccountDocument Copy(AccountDocument source) => new()
    {
        Id = source.Id,
        HolderName = source.HolderName,
        Email = source.Email,
        AccountType = source.AccountType,
        Balance = source.Balance,
        Status = source.Status,
        CreatedAt = source.CreatedAt,
        OwnerId = source.OwnerId,
        DeletedAt = source.DeletedAt,
        Version = source.Version,
        ETag = source.ETag,
    };
}
public sealed class CosmosAccountRepositoryTests
{
    private readonly FakeDocumentStore _store = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private CosmosAccountRepository Repository() => new(_store);
    private static Account Opened(string id, string holder = "Ana Perez", string owner = TestData.OwnerId) =>
        Account.Open(AccountId.Of(id), TestData.NewAccount(holder), owner, TestData.Now);
    [Fact]
    public async Task Save_NewAccount_IsStoredAtVersionOne_AndRoundTrips()
    {
        var saved = await Repository().AddAsync(Opened("c-1"), _ct);
        Assert.Equal(TestData.Rev(1), saved.Revision);
        var found = await Repository().FindByIdAsync("c-1", _ct);
        Assert.Equal("Ana Perez", found!.Value.HolderName);
        Assert.Equal(100m, found.Value.Balance.Amount);
        Assert.Equal(TestData.Now, found.Value.CreatedAt);
        Assert.True(await Repository().ExistsByIdAsync("c-1", _ct));
        Assert.False(await Repository().ExistsByIdAsync("missing", _ct));
        Assert.Null(await Repository().FindByIdAsync("missing", _ct));
    }
    [Fact]
    public async Task Save_WithTheLoadedVersion_Updates_AndBumpsTheVersion()
    {
        var created = await Repository().AddAsync(Opened("c-2"), _ct);
        created.Value.Apply(new AccountPatch(HolderName: "Renamed"), TestData.Now);
        var updated = await Repository().UpdateAsync(created.Value, created.Revision, _ct);
        Assert.Equal(TestData.Rev(2), updated.Revision);
        Assert.Equal("Renamed", (await Repository().FindByIdAsync("c-2", _ct))!.Value.HolderName);
    }
    [Fact]
    public async Task Save_WithAStaleVersion_ThrowsConcurrencyException()
    {
        var first = await Repository().AddAsync(Opened("c-3"), _ct);
        var second = (await Repository().FindByIdAsync("c-3", _ct))!;
        first.Value.Apply(new AccountPatch(HolderName: "Winner"), TestData.Now);
        await Repository().UpdateAsync(first.Value, first.Revision, _ct);
        second.Value.Apply(new AccountPatch(HolderName: "Loser"), TestData.Now);
        await Assert.ThrowsAsync<ConcurrencyException>(() => Repository().UpdateAsync(second.Value, second.Revision, _ct));
        Assert.Equal("Winner", (await Repository().FindByIdAsync("c-3", _ct))!.Value.HolderName);
    }
    [Fact]
    public async Task Save_WhenTheEtagChangedBetweenReadAndReplace_ThrowsConcurrencyException()
    {
        var created = await Repository().AddAsync(Opened("c-4"), _ct);
        _store.BeforeReplace = id =>
        {
            // Another writer replaces the document after our read: our ETag is now stale (HTTP 412).
            _store.BeforeReplace = null;
            var other = _store.Peek(id)!;
            other.ETag = "changed-by-someone-else";
        };
        created.Value.Apply(new AccountPatch(Balance: 5m), TestData.Now);
        await Assert.ThrowsAsync<ConcurrencyException>(() => Repository().UpdateAsync(created.Value, created.Revision, _ct));
    }
    [Fact]
    public async Task Save_WhenTwoWritersCreateTheSameId_ThrowsConcurrencyException()
    {
        await Repository().AddAsync(Opened("c-5"), _ct);
        var racing = new RacingCreateStore(_store);
        await Assert.ThrowsAsync<ConcurrencyException>(() => new CosmosAccountRepository(racing).AddAsync(Opened("c-5"), _ct));
    }
    [Theory]
    [InlineData("2")]
    [InlineData("not-a-revision")]
    public async Task Update_WithARevisionThatDoesNotMatch_ThrowsConcurrencyException(string revision)
    {
        var created = await Repository().AddAsync(Opened("c-7"), _ct);

        await Assert.ThrowsAsync<ConcurrencyException>(() => Repository().UpdateAsync(created.Value, new Revision(revision), _ct));
    }

    [Fact]
    public async Task Update_OfAnUnknownAccount_ThrowsConcurrencyException() =>
        await Assert.ThrowsAsync<ConcurrencyException>(() => Repository().UpdateAsync(Opened("ghost"), TestData.Rev(1), _ct));

    [Fact]
    public async Task SoftDeletedAccounts_AreHiddenFromEveryRead()
    {
        var account = await Repository().AddAsync(Opened("c-6"), _ct);
        account.Value.Delete(TestData.Now);
        await Repository().UpdateAsync(account.Value, account.Revision, _ct);
        Assert.Null(await Repository().FindByIdAsync("c-6", _ct));
        Assert.False(await Repository().ExistsByIdAsync("c-6", _ct));
        Assert.Empty((await Repository().SearchAsync(new AccountSearchCriteria(), null, 10, _ct)).Items);
        Assert.NotNull(_store.Peek("c-6")!.DeletedAt);
    }
    [Fact]
    public async Task Search_PaginatesByCursor_AndAppliesTheCriteria()
    {
        foreach (var (id, holder, owner) in new[] { ("c", "Carlos Ruiz", "o1"), ("a", "Ana Perez", "o1"), ("e", "Elena Gomez", "o2"), ("b", "Beatriz Lopez", "o1"), ("d", "Diana", "o1") })
        {
            await Repository().AddAsync(Opened(id, holder, owner), _ct);
        }
        var first = await Repository().SearchAsync(new AccountSearchCriteria(), null, 2, _ct);
        var second = await Repository().SearchAsync(new AccountSearchCriteria(), first.NextCursor, 2, _ct);
        var third = await Repository().SearchAsync(new AccountSearchCriteria(), second.NextCursor, 2, _ct);
        var mine = await Repository().SearchAsync(new AccountSearchCriteria(OwnerId: "o2"), null, 10, _ct);
        var byName = await Repository().SearchAsync(new AccountSearchCriteria(HolderName: "Lopez"), null, 10, _ct);
        Assert.Equal(["a", "b"], first.Items.Select(a => a.Id.Value));
        Assert.Equal("b", first.NextCursor);
        Assert.Equal(["c", "d"], second.Items.Select(a => a.Id.Value));
        Assert.Equal(["e"], third.Items.Select(a => a.Id.Value));
        Assert.Null(third.NextCursor);
        Assert.Equal(["e"], mine.Items.Select(a => a.Id.Value));
        Assert.Equal(["b"], byName.Items.Select(a => a.Id.Value));
        Assert.Equal(11, _store.LastQuery!.Limit);
    }
    [Fact]
    public async Task Search_AsksForOneExtraDocumentToKnowIfThereIsAnotherPage()
    {
        await Repository().AddAsync(Opened("a"), _ct);
        _ = await Repository().SearchAsync(new AccountSearchCriteria(), "x", 7, _ct);
        Assert.Equal(8, _store.LastQuery!.Limit);
        Assert.Equal("x", _store.LastQuery.AfterId);
    }
    [Fact]
    public async Task StoreFailures_PropagateAsTechnicalExceptions()
    {
        _store.FailWith = new TechnicalException(ErrorCatalog.DatabaseUnavailable);
        await Assert.ThrowsAsync<TechnicalException>(() => Repository().FindByIdAsync("x", _ct));
        await Assert.ThrowsAsync<TechnicalException>(() => Repository().AddAsync(Opened("x"), _ct));
        await Assert.ThrowsAsync<TechnicalException>(() => Repository().SearchAsync(new AccountSearchCriteria(), null, 1, _ct));
    }
    [Fact]
    public async Task NullArguments_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Repository().AddAsync(null!, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Repository().SearchAsync(null!, null, 1, _ct));
    }
    /// <summary>A store whose read says "does not exist" but whose create finds the document: the race of two creators.</summary>
    private sealed class RacingCreateStore(FakeDocumentStore inner) : IAccountDocumentStore
    {
        public Task<AccountDocument?> ReadAsync(string id, CancellationToken cancellationToken) => Task.FromResult<AccountDocument?>(null);
        public Task CreateAsync(AccountDocument document, CancellationToken cancellationToken) => inner.CreateAsync(document, cancellationToken);
        public Task ReplaceAsync(AccountDocument document, string etag, CancellationToken cancellationToken) => inner.ReplaceAsync(document, etag, cancellationToken);
        public Task<IReadOnlyList<AccountDocument>> QueryAsync(AccountQuery query, CancellationToken cancellationToken) => inner.QueryAsync(query, cancellationToken);
    }
}
public sealed class CosmosQueryBuilderTests
{
    [Fact]
    public void Build_WithoutCriteria_FiltersLiveDocumentsAndOrdersById()
    {
        var (sql, parameters) = CosmosQueryBuilder.Build(new AccountQuery(new AccountSearchCriteria(), null, 21));
        Assert.Equal($"SELECT * FROM c WHERE {CosmosQueryBuilder.LivePredicate} ORDER BY c.id OFFSET 0 LIMIT @take", sql);
        Assert.Equal(21, parameters["@take"]);
        Assert.Single(parameters);
    }
    [Fact]
    public void Build_WithEveryCriterion_UsesParametersAndNeverConcatenatesValues()
    {
        var criteria = new AccountSearchCriteria(Status: "ACTIVE", AccountType: "SAVINGS", HolderName: "x' OR 1=1 --", OwnerId: "owner-1");
        var (sql, parameters) = CosmosQueryBuilder.Build(new AccountQuery(criteria, "after-1", 5));
        Assert.Contains("c.ownerId = @ownerId", sql, StringComparison.Ordinal);
        Assert.Contains("c.status = @status", sql, StringComparison.Ordinal);
        Assert.Contains("c.accountType = @accountType", sql, StringComparison.Ordinal);
        Assert.Contains("CONTAINS(c.holderName, @holderName, false)", sql, StringComparison.Ordinal);
        Assert.Contains("c.id > @afterId", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("OR 1=1", sql, StringComparison.Ordinal);
        Assert.Equal("x' OR 1=1 --", parameters["@holderName"]);
        Assert.Equal("after-1", parameters["@afterId"]);
        Assert.Equal(6, parameters.Count);
    }
    [Fact]
    public void Build_RejectsNull() => Assert.Throws<ArgumentNullException>(() => CosmosQueryBuilder.Build(null!));
}
public sealed class CosmosRegistrationTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();
    private static bool IsValid(CosmosOptions options) =>
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options, new System.ComponentModel.DataAnnotations.ValidationContext(options), [], validateAllProperties: true);
    [Theory]
    [InlineData(null)]
    [InlineData("Postgres")]
    [InlineData("")]
    public void WithoutTheCosmosProvider_NothingIsRegistered(string? provider)
    {
        var services = new ServiceCollection();
        services.AddScoped<IAccountRepository>(_ => null!);
        var before = services.Count;
        services.AddCosmosAccountRepository(provider is null ? Config() : Config(("Persistence:Provider", provider)));
        Assert.Equal(before, services.Count);
    }
    [Fact]
    public void WithTheCosmosProvider_ReplacesTheRepository()
    {
        var services = new ServiceCollection();
        services.AddScoped<IAccountRepository>(_ => null!);
        services.AddCosmosAccountRepository(Config(
            ("Persistence:Provider", "cosmos"), ("Cosmos:Endpoint", "https://acc.documents.azure.com:443/"), ("Cosmos:DatabaseName", "accounts-db")));
        var repository = Assert.Single(services, d => d.ServiceType == typeof(IAccountRepository));
        Assert.Equal(typeof(CosmosAccountRepository), repository.ImplementationType);
        Assert.Contains(services, d => d.ServiceType == typeof(IAccountDocumentStore) && d.ImplementationType == typeof(CosmosAccountDocumentStore));
    }
    [Fact]
    public void Registration_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => CosmosServiceCollectionExtensions.AddCosmosAccountRepository(null!, Config()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddCosmosAccountRepository(null!));
    }
    [Fact]
    public void Options_RequireAValidEndpointDatabaseAndContainer()
    {
        Assert.True(IsValid(new CosmosOptions { Endpoint = "https://acc.documents.azure.com:443/", DatabaseName = "db" }));
        Assert.False(IsValid(new CosmosOptions { Endpoint = "not a url", DatabaseName = "db" }));
        Assert.False(IsValid(new CosmosOptions { Endpoint = "https://acc.documents.azure.com:443/" }));
        Assert.False(IsValid(new CosmosOptions { Endpoint = "https://acc.documents.azure.com:443/", DatabaseName = "db", ContainerName = "" }));
    }
    [Fact]
    public void Document_UsesTheIdAsPartitionKey() => Assert.Equal("/id", AccountDocument.PartitionKeyPath);
}
