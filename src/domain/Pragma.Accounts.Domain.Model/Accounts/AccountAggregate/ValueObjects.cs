using System.Net.Mail;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.Sensitive;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;

/// <summary>Account identifier (value object): a UUID v7 string, sortable by creation time.</summary>
public sealed record AccountId : IValueObject
{
    public const int MaxLength = 64;

    private AccountId(string value) => Value = value;

    public string Value { get; }

    /// <summary>Creates a new time-ordered identifier.</summary>
    public static AccountId New(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new AccountId(Guid.CreateVersion7(clock.GetUtcNow()).ToString());
    }

    /// <summary>Wraps an existing identifier after validating it.</summary>
    public static AccountId Of(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"Account id must be 1 to {MaxLength} characters");
        }

        return new AccountId(value);
    }

    public override string ToString() => Value;
}

/// <summary>E-mail address (value object). It is personal data: the exposing DTOs mark it as sensitive.</summary>
public sealed record EmailAddress : IValueObject
{
    public const int MaxLength = 254;

    private EmailAddress(string value) => Value = value;

    [Sensitive(SensitiveClassification.Pii, MaskingStrategy.Email)]
    public string Value { get; }

    /// <summary>Validates and wraps an e-mail address.</summary>
    public static EmailAddress Of(string? value) =>
        TryParse(value, out var email)
            ? email
            : throw new BusinessException(ErrorCatalog.ValidationError, "Email must be a valid address");

    public static bool TryParse(string? value, out EmailAddress email)
    {
        email = null!;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLength
            || !MailAddress.TryCreate(trimmed, out var parsed) || parsed.Address != trimmed)
        {
            return false;
        }

        email = new EmailAddress(trimmed);
        return true;
    }

    public override string ToString() => Value;
}

/// <summary>Non-negative monetary amount with at most four decimals (value object).</summary>
public sealed record Money : IValueObject
{
    public const int MaxScale = 4;

    private Money(decimal amount) => Amount = amount;

    public static Money Zero { get; } = new(0m);

    public decimal Amount { get; }

    public static Money Of(decimal amount)
    {
        if (amount < 0m)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "Balance must be greater than or equal to 0");
        }

        if (decimal.Round(amount, MaxScale) != amount)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"Balance allows at most {MaxScale} decimals");
        }

        return new Money(amount);
    }
}

/// <summary>Valid states of an account.</summary>
public enum AccountStatus
{
    Active,
    Inactive,
    Blocked,
}

/// <summary>Wire codes of <see cref="AccountStatus"/> (ACTIVE, INACTIVE, BLOCKED).</summary>
public static class AccountStatusCodes
{
    public const string Active = "ACTIVE";
    public const string Inactive = "INACTIVE";
    public const string Blocked = "BLOCKED";

    public static string ToCode(this AccountStatus status) => status switch
    {
        AccountStatus.Active => Active,
        AccountStatus.Inactive => Inactive,
        AccountStatus.Blocked => Blocked,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown account status"),
    };

    /// <summary>Case-sensitive parse of a wire code.</summary>
    public static bool TryParse(string? code, out AccountStatus status)
    {
        switch (code)
        {
            case Active:
                status = AccountStatus.Active;
                return true;
            case Inactive:
                status = AccountStatus.Inactive;
                return true;
            case Blocked:
                status = AccountStatus.Blocked;
                return true;
            default:
                status = default;
                return false;
        }
    }

    public static bool IsValid(string? code) => TryParse(code, out _);
}
