using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>
/// Non-negative amount of money in a currency. The scale is limited to the ISO 4217 minor units of the
/// currency (2 for USD, 0 for JPY, 3 for KWD).
/// </summary>
public sealed record MonetaryAmount : IValueObject
{
    private MonetaryAmount(decimal amount, CurrencyCode currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public CurrencyCode Currency { get; }

    public static MonetaryAmount Of(decimal amount, CurrencyCode currency)
    {
        ArgumentNullException.ThrowIfNull(currency);
        if (amount < 0m)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "Amount must be greater than or equal to 0");
        }

        if (decimal.Round(amount, currency.MinorUnits) != amount)
        {
            throw new BusinessException(
                ErrorCatalog.ValidationError,
                $"Amount allows at most {currency.MinorUnits} decimals in {currency.Value}");
        }

        return new MonetaryAmount(amount, currency);
    }

    /// <summary>Zero in the given currency.</summary>
    public static MonetaryAmount Zero(CurrencyCode currency) => Of(0m, currency);

    /// <summary>Sum of two amounts of the same currency.</summary>
    public MonetaryAmount Add(MonetaryAmount other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Currency != Currency)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "Amounts in different currencies cannot be added");
        }

        return Of(Amount + other.Amount, Currency);
    }

    public override string ToString() => $"{Amount.ToString(System.Globalization.CultureInfo.InvariantCulture)} {Currency.Value}";
}
