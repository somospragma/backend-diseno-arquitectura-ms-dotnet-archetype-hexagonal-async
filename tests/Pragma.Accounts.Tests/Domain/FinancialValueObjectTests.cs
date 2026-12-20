using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
namespace Pragma.Accounts.Tests.Domain;
/// <summary>Example-based tests of the financial value objects (the property-based ones are in Properties/).</summary>
public sealed class FinancialValueObjectTests
{
    [Theory]
    [InlineData("USD", 2)]
    [InlineData("EUR", 2)]
    [InlineData("JPY", 0)]
    [InlineData("CLP", 0)]
    [InlineData("KWD", 3)]
    [InlineData("BHD", 3)]
    [InlineData("CLF", 4)]
    public void CurrencyCode_CarriesTheIsoMinorUnits(string code, int minorUnits)
    {
        var currency = CurrencyCode.Of(code);
        Assert.Equal(code, currency.Value);
        Assert.Equal(code, currency.ToString());
        Assert.Equal(minorUnits, currency.MinorUnits);
    }
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("usd")]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("XXX")]
    [InlineData("ZZZ")]
    public void CurrencyCode_RejectsUnknownOrMalformedCodes(string? code)
    {
        Assert.False(CurrencyCode.TryParse(code, out _));
        var ex = Assert.Throws<BusinessException>(() => CurrencyCode.Of(code));
        Assert.Equal(ErrorCatalog.ValidationError, ex.Error);
    }
    [Fact]
    public void CurrencyCode_ActiveCodes_AreSortedUniqueAndParseable()
    {
        Assert.Equal(CurrencyCode.ActiveCodes.Order(StringComparer.Ordinal), CurrencyCode.ActiveCodes);
        Assert.Equal(CurrencyCode.ActiveCodes.Count, CurrencyCode.ActiveCodes.Distinct().Count());
        Assert.All(CurrencyCode.ActiveCodes, code => Assert.Equal(CurrencyCode.CodeLength, CurrencyCode.Of(code).Value.Length));
    }
    [Theory]
    [InlineData("USD", "10.25", true)]
    [InlineData("USD", "10.255", false)]
    [InlineData("JPY", "100", true)]
    [InlineData("JPY", "100.5", false)]
    [InlineData("KWD", "1.234", true)]
    [InlineData("KWD", "1.2345", false)]
    [InlineData("USD", "-0.01", false)]
    public void MonetaryAmount_EnforcesNonNegativeAndTheCurrencyScale(string code, string amount, bool valid)
    {
        var currency = CurrencyCode.Of(code);
        var value = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        if (valid)
        {
            var money = MonetaryAmount.Of(value, currency);
            Assert.Equal(value, money.Amount);
            Assert.Equal(currency, money.Currency);
        }
        else
        {
            Assert.Throws<BusinessException>(() => MonetaryAmount.Of(value, currency));
        }
    }
    [Fact]
    public void MonetaryAmount_AddsSameCurrency_AndRejectsMixedCurrencies()
    {
        var usd = CurrencyCode.Of("USD");
        var sum = MonetaryAmount.Of(1.10m, usd).Add(MonetaryAmount.Of(2.20m, usd));
        Assert.Equal(3.30m, sum.Amount);
        Assert.Equal("3.30 USD", sum.ToString());
        Assert.Equal(0m, MonetaryAmount.Zero(usd).Amount);
        Assert.Throws<BusinessException>(() => sum.Add(MonetaryAmount.Of(1m, CurrencyCode.Of("EUR"))));
        Assert.Throws<ArgumentNullException>(() => sum.Add(null!));
        Assert.Throws<ArgumentNullException>(() => MonetaryAmount.Of(1m, null!));
    }
    [Theory]
    [InlineData("GB82WEST12345698765432")]
    [InlineData("DE89370400440532013000")]
    [InlineData("FR1420041010050500013M02606")]
    [InlineData("ES9121000418450200051332")]
    [InlineData("NL91ABNA0417164300")]
    [InlineData("gb82 west 1234 5698 7654 32")]
    public void Iban_AcceptsValidIdentifiers_AndNormalizesThem(string value)
    {
        var iban = Iban.Of(value);
        Assert.Equal(value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant(), iban.Value);
        Assert.Equal(iban.Value[..2], iban.CountryCode);
        Assert.Equal(iban.Value.Substring(2, 2), iban.CheckDigits);
        Assert.Equal(iban.Value, iban.ToString());
    }
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("GB82WEST12345698765433")]
    [InlineData("GB82WEST1234569876543")]
    [InlineData("1282WEST12345698765432")]
    [InlineData("GBXXWEST12345698765432")]
    [InlineData("GB82")]
    [InlineData("GB82WEST1234569876543212345678901234567")]
    [InlineData("GB82WEST1234-698765432")]
    public void Iban_RejectsInvalidIdentifiers(string? value)
    {
        Assert.False(Iban.TryParse(value, out _));
        Assert.Throws<BusinessException>(() => Iban.Of(value));
    }
    [Fact]
    public void Iban_FromBban_ComputesTheCheckDigits()
    {
        Assert.Equal("GB82WEST12345698765432", Iban.FromBban("GB", "WEST12345698765432").Value);
        Assert.Equal("DE89370400440532013000", Iban.FromBban("de", "370400440532013000").Value);
        Assert.Throws<ArgumentException>(() => Iban.FromBban(" ", "1"));
        Assert.Throws<ArgumentException>(() => Iban.FromBban("GB", " "));
    }
    [Theory]
    [InlineData("DEUTDEFF", "DEUTDEFF")]
    [InlineData("DEUTDEFF500", "DEUTDEFF500")]
    [InlineData(" bofaus3n ", "BOFAUS3N")]
    [InlineData("CHASUS33XXX", "CHASUS33XXX")]
    public void Bic_AcceptsEightOrElevenCharacters(string value, string expected)
    {
        Assert.Equal(expected, Bic.Of(value).Value);
        Assert.Equal(expected, Bic.Of(value).ToString());
    }
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("DEUTDEF")]
    [InlineData("DEUTDEFF5")]
    [InlineData("DEUTDEFF5000")]
    [InlineData("1EUTDEFF")]
    [InlineData("DEUT1EFF")]
    [InlineData("DEUTDE-F")]
    public void Bic_RejectsOtherShapes(string? value)
    {
        Assert.False(Bic.TryParse(value, out _));
        Assert.Throws<BusinessException>(() => Bic.Of(value));
    }
    [Fact]
    public void BalanceStatement_RequiresAccountAndBalance()
    {
        var iban = Iban.Of("GB82WEST12345698765432");
        var balance = MonetaryAmount.Of(10m, CurrencyCode.Of("GBP"));
        var date = new DateOnly(2026, 3, 1);
        var statement = BalanceStatement.Of(iban, balance, date);
        Assert.Equal(iban, statement.Account);
        Assert.Throws<BusinessException>(() => BalanceStatement.Of(null!, balance, date));
        Assert.Throws<BusinessException>(() => BalanceStatement.Of(iban, null!, date));
    }
}
