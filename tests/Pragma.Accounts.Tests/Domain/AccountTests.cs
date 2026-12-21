using Microsoft.Extensions.Time.Testing;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Tests.Domain;

public sealed class AccountTests
{
    [Fact]
    public void Open_CreatesActiveAccountOwnedByCaller_AtVersionZero()
    {
        var account = Account.Open(AccountId.Of("acc-9"), TestData.NewAccount("  Ana Perez  "), TestData.OwnerId, TestData.Now);

        Assert.Equal("acc-9", account.Id.Value);
        Assert.Equal("Ana Perez", account.HolderName);
        Assert.Equal(AccountStatus.Active, account.Status);
        Assert.Equal(TestData.OwnerId, account.OwnerId);
        Assert.Equal(TestData.Now, account.CreatedAt);
        Assert.Equal(0, account.Version);
        Assert.Null(account.DeletedAt);
    }

    [Theory]
    [InlineData("", "ana@example.com", "SAVINGS", 1)]
    [InlineData("Ana", "not-an-email", "SAVINGS", 1)]
    [InlineData("Ana", "ana@example.com", "", 1)]
    [InlineData("Ana", "ana@example.com", "SAVINGS", -1)]
    public void Open_InvalidData_IsRejected(string holder, string email, string type, int balance)
    {
        var data = new NewAccount(holder, email, type, balance);

        var ex = Assert.Throws<BusinessException>(() => Account.Open(AccountId.Of("a"), data, "owner", TestData.Now));

        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
    }

    [Fact]
    public void Open_RequiresOwner() =>
        Assert.Throws<ArgumentException>(() => Account.Open(AccountId.Of("a"), TestData.NewAccount(), " ", TestData.Now));

    [Fact]
    public void Restore_WithUnknownStatus_IsRejected()
    {
        var ex = Assert.Throws<BusinessException>(() =>
            Account.Restore("a", "Ana", "ana@example.com", "SAVINGS", 1m, "CLOSED", TestData.Now, "owner", null, 1));

        Assert.Equal(ErrorCatalog.AccountInvalidState, ex.Error);
    }

    [Fact]
    public void Replace_ChangesEveryMutableField_AndKeepsIdentity()
    {
        var account = TestData.Account();

        account.Replace(new AccountChanges("Luis", "luis@example.com", "CHECKING", 5m, AccountStatusCodes.Blocked), TestData.Now);

        Assert.Equal("acc-1", account.Id.Value);
        Assert.Equal("Luis", account.HolderName);
        Assert.Equal("luis@example.com", account.Email.Value);
        Assert.Equal("CHECKING", account.AccountType);
        Assert.Equal(5m, account.Balance.Amount);
        Assert.Equal(AccountStatus.Blocked, account.Status);
        Assert.Equal(TestData.Now, account.CreatedAt);
    }

    [Fact]
    public void Replace_WithInvalidStatus_ThrowsInvalidState_AndChangesNothing()
    {
        var account = TestData.Account();

        var ex = Assert.Throws<BusinessException>(() =>
            account.Replace(new AccountChanges("Luis", "luis@example.com", "CHECKING", 5m, "CLOSED"), TestData.Now));

        Assert.Equal(ErrorCatalog.AccountInvalidState, ex.Error);
        Assert.Equal("Status 'CLOSED' is not valid", ex.Message);
        Assert.Equal("Ana Perez", account.HolderName);
    }

    [Fact]
    public void Apply_WithAllFields_ReplacesEveryField()
    {
        var account = TestData.Account();

        account.Apply(new AccountPatch("Luis", "luis@example.com", "CHECKING", 5m, AccountStatusCodes.Blocked), TestData.Now);

        Assert.Equal("Luis", account.HolderName);
        Assert.Equal("luis@example.com", account.Email.Value);
        Assert.Equal("CHECKING", account.AccountType);
        Assert.Equal(5m, account.Balance.Amount);
        Assert.Equal(AccountStatus.Blocked, account.Status);
    }

    [Fact]
    public void Apply_WithEmptyPatch_KeepsCurrentValues()
    {
        var account = TestData.Account();

        account.Apply(new AccountPatch(HolderName: " ", Email: ""), TestData.Now);

        Assert.Equal("Ana Perez", account.HolderName);
        Assert.Equal("ana.perez@example.com", account.Email.Value);
        Assert.Equal("SAVINGS", account.AccountType);
        Assert.Equal(100m, account.Balance.Amount);
        Assert.Equal(AccountStatus.Active, account.Status);
    }

    [Fact]
    public void Apply_WithOneInvalidField_IsAtomic()
    {
        var account = TestData.Account();

        Assert.Throws<BusinessException>(() => account.Apply(new AccountPatch(HolderName: "Luis", Status: "NOPE"), TestData.Now));

        Assert.Equal("Ana Perez", account.HolderName);
    }

    [Fact]
    public void Delete_MarksSoftDeleted_AndCannotRepeat()
    {
        var account = TestData.Account();
        var clock = new FakeTimeProvider(TestData.Now);

        account.Delete(clock.GetUtcNow());

        Assert.Equal(TestData.Now, account.DeletedAt);
        Assert.Throws<AccountNotFoundException>(() => account.Delete(clock.GetUtcNow()));
    }

    [Fact]
    public void EnsureAccessibleBy_AllowsOwnerAndAdmin_RejectsOthers()
    {
        var account = TestData.Account();

        account.EnsureAccessibleBy(TestData.Owner);
        account.EnsureAccessibleBy(TestData.Admin);
        var ex = Assert.Throws<ForbiddenException>(() => account.EnsureAccessibleBy(TestData.Other));
        Assert.Equal(ErrorCatalog.Forbidden, ex.Error);
    }

    [Fact]
    public void EnsureVersion_RejectsStaleVersion()
    {
        var account = TestData.Account(version: 3);

        account.EnsureVersion(3);
        var ex = Assert.Throws<ConcurrencyException>(() => account.EnsureVersion(2));
        Assert.Equal(ErrorCatalog.PreconditionFailed, ex.Error);
    }

    [Fact]
    public void Open_RecordsAnAccountOpenedEvent()
    {
        var account = Account.Open(AccountId.Of("acc-9"), TestData.NewAccount(), TestData.OwnerId, TestData.Now);
        var opened = Assert.IsType<AccountOpened>(Assert.Single(account.DomainEvents));
        Assert.Equal(AccountEventTypes.Created, opened.Type);
        Assert.Equal("acc-9", opened.AggregateId);
        Assert.Equal(TestData.Now, opened.OccurredAt);
        Assert.Equal(DomainEvent.CurrentSchemaVersion, opened.SchemaVersion);
        Assert.Equal(7, Guid.Parse(opened.EventId).Version);
    }
    [Fact]
    public void Restore_RecordsNoEvents() => Assert.Empty(TestData.Account().DomainEvents);
    [Fact]
    public void Replace_RecordsAnAccountUpdatedEvent_WithTheGivenTime()
    {
        var account = TestData.Account();
        var later = TestData.Now.AddMinutes(5);
        account.Replace(new AccountChanges("Luis", "luis@example.com", "CHECKING", 5m, AccountStatusCodes.Active), later);
        var updated = Assert.IsType<AccountUpdated>(Assert.Single(account.DomainEvents));
        Assert.Equal(AccountEventTypes.Updated, updated.Type);
        Assert.Equal("acc-1", updated.AggregateId);
        Assert.Equal(later, updated.OccurredAt);
    }
    [Fact]
    public void Apply_RecordsAnAccountUpdatedEvent()
    {
        var account = TestData.Account();
        account.Apply(new AccountPatch(Balance: 7m), TestData.Now);
        Assert.IsType<AccountUpdated>(Assert.Single(account.DomainEvents));
    }
    [Fact]
    public void Delete_RecordsAnAccountDeletedEvent()
    {
        var account = TestData.Account();
        account.Delete(TestData.Now);
        var deleted = Assert.IsType<AccountDeleted>(Assert.Single(account.DomainEvents));
        Assert.Equal(AccountEventTypes.Deleted, deleted.Type);
    }
    [Fact]
    public void RejectedChanges_RecordNoEvent()
    {
        var account = TestData.Account();
        Assert.Throws<BusinessException>(() => account.Replace(new AccountChanges("Luis", "luis@example.com", "CHECKING", 5m, "CLOSED"), TestData.Now));
        Assert.Throws<BusinessException>(() => account.Apply(new AccountPatch(Status: "NOPE"), TestData.Now));
        account.Delete(TestData.Now);
        Assert.Throws<AccountNotFoundException>(() => account.Delete(TestData.Now));
        Assert.Single(account.DomainEvents);
    }
    [Fact]
    public void Account_IsAnAggregateRoot_ComparedByIdentity()
    {
        Assert.IsAssignableFrom<AggregateRoot<AccountId>>(TestData.Account());
        Assert.Equal(TestData.Account(version: 1), TestData.Account(version: 9, holder: "Other"));
        Assert.NotEqual(TestData.Account("a"), TestData.Account("b"));
    }
    [Fact]
    public void AccountNotFoundException_CarriesCatalogCode()
    {
        var ex = new AccountNotFoundException("acc-9");

        Assert.Equal(ErrorCatalog.AccountNotFound, ex.Error);
        Assert.Equal("acc-9", ex.AccountId);
        Assert.Contains("acc-9", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TechnicalException_UsesDefaultMessageWhenNoneGiven()
    {
        var ex = new TechnicalException(ErrorCatalog.CreditScoreUnavailable);

        Assert.Equal(ErrorCatalog.CreditScoreUnavailable.DefaultMessage, ex.Message);
    }
}

public sealed class ValueObjectTests
{
    [Fact]
    public void AccountId_New_IsTimeOrderedUuidV7()
    {
        var clock = new FakeTimeProvider(TestData.Now);

        var first = AccountId.New(clock);
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = AccountId.New(clock);

        Assert.Equal(7, Guid.Parse(first.Value).Version);
        Assert.True(string.CompareOrdinal(first.Value, second.Value) < 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void AccountId_Of_RejectsBlank(string? value) =>
        Assert.Throws<BusinessException>(() => AccountId.Of(value));

    [Fact]
    public void AccountId_Of_RejectsTooLong() =>
        Assert.Throws<BusinessException>(() => AccountId.Of(new string('x', AccountId.MaxLength + 1)));

    [Fact]
    public void AccountId_Equality_IsByValue()
    {
        Assert.Equal(AccountId.Of("a"), AccountId.Of("a"));
        Assert.Equal("a", AccountId.Of("a").ToString());
    }

    [Theory]
    [InlineData("ana@example.com", true)]
    [InlineData("  ana@example.com  ", true)]
    [InlineData("Ana <ana@example.com>", false)]
    [InlineData("no-at-sign", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void EmailAddress_TryParse(string? value, bool expected) =>
        Assert.Equal(expected, EmailAddress.TryParse(value, out _));

    [Fact]
    public void EmailAddress_Of_TrimsAndKeepsValue() =>
        Assert.Equal("ana@example.com", EmailAddress.Of(" ana@example.com ").ToString());

    [Fact]
    public void EmailAddress_RejectsOverlongValue() =>
        Assert.False(EmailAddress.TryParse(new string('a', EmailAddress.MaxLength) + "@example.com", out _));

    [Theory]
    [InlineData(0, true)]
    [InlineData(10.1234, true)]
    [InlineData(-0.01, false)]
    [InlineData(10.12345, false)]
    public void Money_Of_EnforcesNonNegativeAndScale(double amount, bool valid)
    {
        var value = (decimal)amount;
        if (valid)
        {
            Assert.Equal(value, Money.Of(value).Amount);
        }
        else
        {
            Assert.Throws<BusinessException>(() => Money.Of(value));
        }
    }

    [Fact]
    public void Money_Zero_IsZero() => Assert.Equal(0m, Money.Zero.Amount);

    [Theory]
    [InlineData("ACTIVE", true)]
    [InlineData("INACTIVE", true)]
    [InlineData("BLOCKED", true)]
    [InlineData("active", false)]
    [InlineData(null, false)]
    public void AccountStatusCodes_IsValid(string? code, bool expected) =>
        Assert.Equal(expected, AccountStatusCodes.IsValid(code));

    [Theory]
    [InlineData(AccountStatus.Active, "ACTIVE")]
    [InlineData(AccountStatus.Inactive, "INACTIVE")]
    [InlineData(AccountStatus.Blocked, "BLOCKED")]
    public void AccountStatusCodes_RoundTrip(AccountStatus status, string code)
    {
        Assert.Equal(code, status.ToCode());
        Assert.True(AccountStatusCodes.TryParse(code, out var parsed));
        Assert.Equal(status, parsed);
    }

    [Fact]
    public void AccountStatusCodes_ToCode_RejectsUnknownEnumValue() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ((AccountStatus)99).ToCode());
}
