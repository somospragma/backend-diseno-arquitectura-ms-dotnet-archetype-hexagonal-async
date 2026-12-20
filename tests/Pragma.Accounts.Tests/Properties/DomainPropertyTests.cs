using System.Globalization;
using FsCheck.Xunit;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
namespace Pragma.Accounts.Tests.Properties;
/// <summary>
/// Property-based tests (FsCheck) of the domain. Inputs are derived from primitive generators into valid domain
/// values (no raw random strings). On a failure FsCheck prints the seed and the shrunk input: replay it with
/// [Property(Replay = "seed,gamma")] and keep the minimal case as an example-based test.
/// </summary>
public sealed class DomainPropertyTests
{
    private static readonly string[] AccountTypes = ["SAVINGS", "CHECKING", "PAYROLL", "STUDENT"];
    internal static decimal Pow10(int exponent)
    {
        var value = 1m;
        for (var i = 0; i < exponent; i++)
        {
            value *= 10m;
        }
        return value;
    }
    internal static CurrencyCode CurrencyAt(byte index) => CurrencyCode.Of(CurrencyCode.ActiveCodes[index % CurrencyCode.ActiveCodes.Count]);
    internal static string Letters(uint seed, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = (char)('A' + (int)(seed % 26));
            seed = (seed / 26) + (seed * 7) + 3;
        }
        return new string(chars);
    }
    /// <summary>A valid IBAN: two letter country, 14 digit BBAN and computed check digits.</summary>
    internal static Iban IbanFrom(uint countrySeed, ulong bbanSeed) =>
        Iban.FromBban(Letters(countrySeed, 2), (bbanSeed % 100_000_000_000_000UL).ToString("D14", CultureInfo.InvariantCulture));
    // ---- Money ------------------------------------------------------------------------------
    [Property]
    public bool Money_AcceptsEveryNonNegativeAmountWithUpToFourDecimals(uint units, byte decimals)
    {
        var scale = decimals % (Money.MaxScale + 1);
        var amount = units / Pow10(scale);
        return Money.Of(amount).Amount == amount;
    }
    [Property]
    public bool Money_RejectsEveryNegativeAmount(uint units) =>
        Throws(() => Money.Of(-((decimal)units + 1m) / 100m));
    [Property]
    public bool Money_RejectsMoreThanFourDecimals(uint units) =>
        Throws(() => Money.Of((((decimal)units * 10m) + 1m) / Pow10(Money.MaxScale + 1)));
    // ---- MonetaryAmount ---------------------------------------------------------------------
    [Property]
    public bool MonetaryAmount_AcceptsAmountsWithinTheCurrencyMinorUnits(byte currencyIndex, uint units)
    {
        var currency = CurrencyAt(currencyIndex);
        var amount = units / Pow10(currency.MinorUnits);
        var money = MonetaryAmount.Of(amount, currency);
        return money.Amount == amount && money.Currency == currency;
    }
    [Property]
    public bool MonetaryAmount_RejectsOneDecimalMoreThanTheCurrencyAllows(byte currencyIndex, uint units)
    {
        var currency = CurrencyAt(currencyIndex);
        var tooPrecise = (((decimal)units * 10m) + 1m) / Pow10(currency.MinorUnits + 1);
        return Throws(() => MonetaryAmount.Of(tooPrecise, currency));
    }
    [Property]
    public bool MonetaryAmount_AdditionIsCommutative(byte currencyIndex, uint left, uint right)
    {
        var currency = CurrencyAt(currencyIndex);
        var a = MonetaryAmount.Of(left / Pow10(currency.MinorUnits), currency);
        var b = MonetaryAmount.Of(right / Pow10(currency.MinorUnits), currency);
        return a.Add(b) == b.Add(a);
    }
    // ---- CurrencyCode -----------------------------------------------------------------------
    [Property]
    public bool CurrencyCode_ParsesExactlyTheActiveCodes(uint seed)
    {
        var code = Letters(seed, CurrencyCode.CodeLength);
        return CurrencyCode.TryParse(code, out _) == CurrencyCode.ActiveCodes.Contains(code);
    }
    [Property]
    public bool CurrencyCode_EveryActiveCodeRoundTrips(byte index)
    {
        var currency = CurrencyAt(index);
        return CurrencyCode.Of(currency.Value) == currency && currency.MinorUnits is >= 0 and <= 4;
    }
    // ---- Iban -------------------------------------------------------------------------------
    [Property]
    public bool Iban_EveryGeneratedIbanIsValid_AndKeepsItsNormalizedForm(uint country, ulong bban)
    {
        var iban = IbanFrom(country, bban);
        var spaced = string.Join(' ', iban.Value.Chunk(4).Select(chunk => new string(chunk)));
        return Iban.TryParse(iban.Value, out var parsed) && parsed == iban && Iban.Of(spaced.ToLowerInvariant()) == iban;
    }
    [Property]
    public bool Iban_AlteringOneDigitOfTheAccountNumber_IsAlwaysDetected(uint country, ulong bban, byte position, byte delta)
    {
        var iban = IbanFrom(country, bban).Value.ToCharArray();
        var index = 4 + (position % (iban.Length - 4));
        iban[index] = (char)('0' + (((iban[index] - '0') + 1 + (delta % 9)) % 10));
        return !Iban.TryParse(new string(iban), out _);
    }
    // ---- Bic --------------------------------------------------------------------------------
    [Property]
    public bool Bic_EveryGeneratedBicIsValid(uint institution, uint country, ushort location, bool withBranch)
    {
        var value = Letters(institution, 4) + Letters(country, 2) + (location % 1296).ToString("X2", CultureInfo.InvariantCulture)[..2].PadLeft(2, '0')
            + (withBranch ? "XXX" : string.Empty);
        return Bic.TryParse(value, out var bic) && bic.Value == value && Bic.TryParse(value.ToLowerInvariant(), out _);
    }
    [Property]
    public bool Bic_WithAnInvalidLength_IsRejected(byte length)
    {
        var size = length % 20;
        return size is Bic.ShortLength or Bic.LongLength || !Bic.TryParse(new string('A', size), out _);
    }
    // ---- Account aggregate ------------------------------------------------------------------
    [Property]
    public bool Account_RestoreOfTheSnapshotOfAnOpenedAccount_ReproducesIt(byte number, uint cents, byte typeIndex, bool deleted)
    {
        var at = new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);
        var data = new NewAccount(
            $"Holder {number}", $"holder{number}@example.com", AccountTypes[typeIndex % AccountTypes.Length], cents / 100m);
        var opened = Account.Open(AccountId.Of($"acc-{number}"), data, "owner-1", at);
        if (deleted)
        {
            opened.Delete(at.AddMinutes(1));
        }
        var restored = Account.Restore(
            opened.Id.Value, opened.HolderName, opened.Email.Value, opened.AccountType, opened.Balance.Amount,
            opened.Status.ToCode(), opened.CreatedAt, opened.OwnerId, opened.DeletedAt, opened.Version);
        return restored.Equals(opened)
            && restored.HolderName == opened.HolderName
            && restored.Email == opened.Email
            && restored.AccountType == opened.AccountType
            && restored.Balance == opened.Balance
            && restored.Status == opened.Status
            && restored.CreatedAt == opened.CreatedAt
            && restored.DeletedAt == opened.DeletedAt
            && restored.DomainEvents.Count == 0
            && opened.DomainEvents.Count == (deleted ? 2 : 1);
    }
    [Property]
    public bool Account_EveryOpenedAccountRecordsExactlyOneOpenedEventWithAUuidV7(byte number)
    {
        var at = new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);
        var opened = Account.Open(AccountId.Of($"acc-{number}"), new NewAccount("Holder", "holder@example.com", "SAVINGS", 1m), "owner-1", at);
        var domainEvent = Assert.Single(opened.DomainEvents);
        return domainEvent is AccountOpened && Guid.Parse(domainEvent.EventId).Version == 7 && domainEvent.AggregateId == $"acc-{number}";
    }
    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (BusinessException)
        {
            return true;
        }
    }
}
