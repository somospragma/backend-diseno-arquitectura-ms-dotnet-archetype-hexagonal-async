using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts;

/// <summary>
/// Closing balance of an account on a date, the domain view of an ISO 20022 camt.053 statement
/// (profile iso20022, see docs/profiles.md). It is a value object: the adapter maps it to and from XML.
/// </summary>
public sealed record BalanceStatement : IValueObject
{
    private BalanceStatement(Iban account, MonetaryAmount balance, DateOnly date)
    {
        Account = account;
        Balance = balance;
        Date = date;
    }

    /// <summary>IBAN that identifies the account.</summary>
    public Iban Account { get; }

    /// <summary>Closing booked balance (non-negative: reported as a credit).</summary>
    public MonetaryAmount Balance { get; }

    /// <summary>Value date of the balance.</summary>
    public DateOnly Date { get; }

    /// <summary>Validated factory that rejects missing parts.</summary>
    public static BalanceStatement Of(Iban account, MonetaryAmount balance, DateOnly date)
    {
        if (account is null || balance is null)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "A balance statement needs an account and a balance");
        }

        return new BalanceStatement(account, balance, date);
    }
}
