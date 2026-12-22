using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Domain;

public sealed class UseCaseTests
{
    /// <summary>Simulates the EF retrying execution strategy: the action runs twice (the first result is discarded).</summary>
    private sealed class RetryingUnitOfWork : IUnitOfWork
    {
        public int Runs { get; private set; }
        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
        {
            Runs++;
            _ = await action(cancellationToken);
            Runs++;
            return await action(cancellationToken);
        }
    }
    private readonly IAccountRepository _accounts = Substitute.For<IAccountRepository>();
    private readonly ICacheGateway _cache = Substitute.For<ICacheGateway>();
    private readonly IEventPublisher _events = Substitute.For<IEventPublisher>();
    private readonly ICreditScoreGateway _scores = Substitute.For<ICreditScoreGateway>();
    private readonly PassthroughUnitOfWork _unitOfWork = new();
    private readonly FakeTimeProvider _clock = new(TestData.Now);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public UseCaseTests()
    {
        _accounts.AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), TestData.Rev(1)));
        _accounts.UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>())
            .Returns(call => new Versioned<Account>(call.Arg<Account>(), TestData.Rev(2)));
    }

    private CreateAccountUseCase Create() => new(_accounts, _events, _unitOfWork, _clock);

    private UpdateAccountUseCase Update() => new(_accounts, _cache, _events, _unitOfWork, _clock);

    private PatchAccountUseCase Patch() => new(_accounts, _cache, _events, _unitOfWork, _clock);

    private DeleteAccountUseCase Delete() => new(_accounts, _cache, _events, _unitOfWork, _clock);

    private static AccountChanges Changes(string holder = "Nuevo") => new(holder, "nuevo@example.com", "CHECKING", 10m, AccountStatusCodes.Active);

    [Fact]
    public async Task Create_GeneratesIdOwnerAndActivatesAndRecordsEventInTheSameUnitOfWork()
    {
        var created = await Create().ExecuteAsync(TestData.NewAccount(), TestData.Owner, _ct);

        Assert.Equal(7, Guid.Parse(created.Value.Id.Value).Version);
        Assert.Equal(TestData.OwnerId, created.Value.OwnerId);
        Assert.Equal(AccountStatus.Active, created.Value.Status);
        Assert.Equal(TestData.Now, created.Value.CreatedAt);
        Assert.Equal(1, _unitOfWork.Executions);
        await _events.Received(1).PublishAsync(
            Arg.Is<IDomainEvent>(e => e.AggregateId == created.Value.Id.Value && e.Type == AccountEventTypes.Created
                && e.OccurredAt == TestData.Now && e.SchemaVersion == DomainEvent.CurrentSchemaVersion && Guid.Parse(e.EventId).Version == 7),
            _ct);
    }

    [Fact]
    public async Task Create_PublishesTheEventsOfTheAggregate_AndClearsThemAfterTheUnitOfWork()
    {
        var created = await Create().ExecuteAsync(TestData.NewAccount(), TestData.Owner, _ct);
        Assert.Empty(created.Value.DomainEvents);
        await _events.Received(1).PublishAsync(Arg.Any<IDomainEvent>(), _ct);
    }
    [Fact]
    public async Task Update_ReplaysTheEventsWhenTheUnitOfWorkRetriesTheAction()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());
        var retrying = new RetryingUnitOfWork();
        var useCase = new UpdateAccountUseCase(_accounts, _cache, _events, retrying, _clock);
        await useCase.ExecuteAsync("acc-1", Changes(), TestData.Rev(1), TestData.Owner, _ct);
        Assert.Equal(2, retrying.Runs);
        await _events.Received(2).PublishAsync(Arg.Is<IDomainEvent>(e => e.Type == AccountEventTypes.Updated), _ct);
    }
    [Fact]
    public async Task Create_InvalidData_SavesNothing()
    {
        await Assert.ThrowsAsync<BusinessException>(() =>
            Create().ExecuteAsync(new NewAccount("", "x@example.com", "SAVINGS", 1m), TestData.Owner, _ct));

        await _accounts.DidNotReceive().AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>());
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
        Assert.Equal(0, _unitOfWork.Executions);
    }

    [Fact]
    public async Task Create_WhenEventCannotBeRecorded_PropagatesSoTheTransactionRollsBack()
    {
        _events.PublishAsync(Arg.Any<IDomainEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TechnicalException(ErrorCatalog.DatabaseUnavailable));

        await Assert.ThrowsAsync<TechnicalException>(() => Create().ExecuteAsync(TestData.NewAccount(), TestData.Owner, _ct));
    }

    [Fact]
    public async Task NullArguments_AreRejected()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Create().ExecuteAsync(null!, TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Create().ExecuteAsync(TestData.NewAccount(), null!, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Update().ExecuteAsync("a", null!, TestData.Rev(1), TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Patch().ExecuteAsync("a", null!, TestData.Rev(1), TestData.Owner, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => new SearchAccountsUseCase(_accounts).ExecuteAsync(null!, TestData.Owner, null, 10, _ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => Delete().ExecuteAsync("a", null, null!, _ct));
        await _accounts.DidNotReceive().FindByIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_CacheHit_DoesNotQueryGateway()
    {
        _cache.GetAsync("acc-1", _ct).Returns(TestData.Stored());

        var account = await new GetAccountUseCase(_accounts, _cache).ExecuteAsync("acc-1", TestData.Owner, _ct);

        Assert.Equal("acc-1", account.Value.Id.Value);
        await _accounts.DidNotReceive().FindByIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_CacheMiss_LoadsAndCaches()
    {
        var stored = TestData.Stored();
        _accounts.FindByIdAsync("acc-1", _ct).Returns(stored);

        var account = await new GetAccountUseCase(_accounts, _cache).ExecuteAsync("acc-1", TestData.Owner, _ct);

        Assert.Same(stored, account);
        await _cache.Received(1).SetAsync(stored, _ct);
    }

    [Fact]
    public async Task Get_NotFound_Throws() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() =>
            new GetAccountUseCase(_accounts, _cache).ExecuteAsync("missing", TestData.Owner, _ct));

    [Fact]
    public async Task Get_AnotherOwnersAccount_IsForbidden_EvenWhenCached()
    {
        _cache.GetAsync("acc-1", _ct).Returns(TestData.Stored());

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new GetAccountUseCase(_accounts, _cache).ExecuteAsync("acc-1", TestData.Other, _ct));
    }

    [Fact]
    public async Task Get_AdminCanReadAnyAccount()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        var account = await new GetAccountUseCase(_accounts, _cache).ExecuteAsync("acc-1", TestData.Admin, _ct);

        Assert.Equal("acc-1", account.Value.Id.Value);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50, 50)]
    [InlineData(1000, ListAccountsUseCase.MaxPageSize)]
    public async Task List_ClampsLimit(int requested, int expected)
    {
        _accounts.SearchAsync(Arg.Any<AccountSearchCriteria>(), Arg.Any<string?>(), Arg.Any<int>(), _ct)
            .Returns(new Page<Account>([], null));

        await new ListAccountsUseCase(_accounts).ExecuteAsync(TestData.Owner, null, requested, _ct);

        await _accounts.Received(1).SearchAsync(Arg.Any<AccountSearchCriteria>(), null, expected, _ct);
    }

    [Fact]
    public async Task List_NonAdminIsScopedToOwnAccounts_AdminSeesAll()
    {
        _accounts.SearchAsync(Arg.Any<AccountSearchCriteria>(), Arg.Any<string?>(), Arg.Any<int>(), _ct)
            .Returns(new Page<Account>([], null));
        var useCase = new ListAccountsUseCase(_accounts);

        await useCase.ExecuteAsync(TestData.Owner, "cursor", 10, _ct);
        await useCase.ExecuteAsync(TestData.Admin, null, 10, _ct);

        await _accounts.Received(1).SearchAsync(Arg.Is<AccountSearchCriteria>(c => c.OwnerId == TestData.OwnerId), "cursor", 10, _ct);
        await _accounts.Received(1).SearchAsync(Arg.Is<AccountSearchCriteria>(c => c.OwnerId == null), null, 10, _ct);
    }

    [Fact]
    public async Task Update_AppliesChanges_EvictsCacheAndRecordsEvent()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        var updated = await Update().ExecuteAsync("acc-1", Changes(), TestData.Rev(1), TestData.Owner, _ct);

        Assert.Equal("acc-1", updated.Value.Id.Value);
        Assert.Equal(TestData.Now, updated.Value.CreatedAt);
        Assert.Equal("Nuevo", updated.Value.HolderName);
        await _cache.Received(1).EvictAsync("acc-1", _ct);
        await _events.Received(1).PublishAsync(Arg.Is<IDomainEvent>(e => e.Type == AccountEventTypes.Updated && e.AggregateId == "acc-1"), _ct);
    }

    [Fact]
    public async Task Update_NotFound_Throws() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() => Update().ExecuteAsync("missing", Changes(), TestData.Rev(1), TestData.Owner, _ct));

    [Fact]
    public async Task Update_StaleVersion_ThrowsPreconditionFailed_AndSavesNothing()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored(version: 5));

        var ex = await Assert.ThrowsAsync<ConcurrencyException>(() => Update().ExecuteAsync("acc-1", Changes(), TestData.Rev(4), TestData.Owner, _ct));

        Assert.Equal(ErrorCatalog.PreconditionFailed, ex.Error);
        await _accounts.DidNotReceive().AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>());
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_AnotherOwner_IsForbidden()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        await Assert.ThrowsAsync<ForbiddenException>(() => Update().ExecuteAsync("acc-1", Changes(), TestData.Rev(1), TestData.Other, _ct));
        await _accounts.DidNotReceive().AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>());
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_InvalidStatus_ThrowsInvalidState()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            Update().ExecuteAsync("acc-1", Changes() with { Status = "CLOSED" }, TestData.Rev(1), TestData.Owner, _ct));

        Assert.Equal(ErrorCatalog.AccountInvalidState, ex.Error);
        Assert.Equal("Status 'CLOSED' is not valid", ex.Message);
        await _accounts.DidNotReceive().AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>());
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Patch_AppliesOnlyPresentFields()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        var patched = await Patch().ExecuteAsync("acc-1", new AccountPatch(Balance: 250m), TestData.Rev(1), TestData.Owner, _ct);

        Assert.Equal(250m, patched.Value.Balance.Amount);
        Assert.Equal("Ana Perez", patched.Value.HolderName);
        await _cache.Received(1).EvictAsync("acc-1", _ct);
    }

    [Fact]
    public async Task Patch_NotFound_Throws() =>
        await Assert.ThrowsAsync<AccountNotFoundException>(() => Patch().ExecuteAsync("missing", new AccountPatch(), TestData.Rev(1), TestData.Owner, _ct));

    [Fact]
    public async Task Delete_AdminSoftDeletes_EvictsAndRecordsEvent()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        await Delete().ExecuteAsync("acc-1", TestData.Rev(1), TestData.Admin, _ct);

        await _accounts.Received(1).UpdateAsync(Arg.Is<Account>(a => a.DeletedAt == TestData.Now), TestData.Rev(1), _ct);
        await _cache.Received(1).EvictAsync("acc-1", _ct);
        await _events.Received(1).PublishAsync(Arg.Is<IDomainEvent>(e => e.Type == AccountEventTypes.Deleted && e.AggregateId == "acc-1"), _ct);
    }

    [Fact]
    public async Task Delete_NonAdmin_IsForbidden_EvenForTheOwner()
    {
        await Assert.ThrowsAsync<ForbiddenException>(() => Delete().ExecuteAsync("acc-1", null, TestData.Owner, _ct));

        await _accounts.DidNotReceive().FindByIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NotFound_Throws()
    {
        await Assert.ThrowsAsync<AccountNotFoundException>(() => Delete().ExecuteAsync("missing", null, TestData.Admin, _ct));

        await _accounts.DidNotReceive().AddAsync(Arg.Any<Account>(), Arg.Any<CancellationToken>());
        await _accounts.DidNotReceive().UpdateAsync(Arg.Any<Account>(), Arg.Any<Revision>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_StaleVersion_ThrowsPreconditionFailed()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored(version: 2));

        await Assert.ThrowsAsync<ConcurrencyException>(() => Delete().ExecuteAsync("acc-1", TestData.Rev(1), TestData.Admin, _ct));
    }

    [Fact]
    public async Task Search_PassesCriteriaScopedToTheCallerAndClampedLimit()
    {
        _accounts.SearchAsync(Arg.Any<AccountSearchCriteria>(), Arg.Any<string?>(), Arg.Any<int>(), _ct).Returns(new Page<Account>([], null));
        var criteria = new AccountSearchCriteria(Status: AccountStatusCodes.Active, OwnerId: "someone-else");

        await new SearchAccountsUseCase(_accounts).ExecuteAsync(criteria, TestData.Owner, "after", 500, _ct);
        await new SearchAccountsUseCase(_accounts).ExecuteAsync(criteria, TestData.Admin, null, 5, _ct);

        await _accounts.Received(1).SearchAsync(
            Arg.Is<AccountSearchCriteria>(c => c.OwnerId == TestData.OwnerId && c.Status == "ACTIVE"), "after", ListAccountsUseCase.MaxPageSize, _ct);
        await _accounts.Received(1).SearchAsync(Arg.Is<AccountSearchCriteria>(c => c.OwnerId == "someone-else"), null, 5, _ct);
    }

    [Fact]
    public async Task CreditScore_ExistingOwnAccount_ReturnsProviderScore()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());
        _scores.GetAsync("acc-1", _ct).Returns(new CreditScore("acc-1", 720, "A"));

        var score = await new GetCreditScoreUseCase(_accounts, _scores).ExecuteAsync("acc-1", TestData.Owner, _ct);

        Assert.Equal(720, score.Score);
    }

    [Fact]
    public async Task CreditScore_MissingAccount_Throws()
    {
        await Assert.ThrowsAsync<AccountNotFoundException>(() =>
            new GetCreditScoreUseCase(_accounts, _scores).ExecuteAsync("missing", TestData.Owner, _ct));
        await _scores.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreditScore_AnotherOwnersAccount_IsForbidden()
    {
        _accounts.FindByIdAsync("acc-1", _ct).Returns(TestData.Stored());

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new GetCreditScoreUseCase(_accounts, _scores).ExecuteAsync("acc-1", TestData.Other, _ct));
        await _scores.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
