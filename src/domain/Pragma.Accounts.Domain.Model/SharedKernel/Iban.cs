using System.Globalization;
using System.Text;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>
/// International Bank Account Number (ISO 13616). The value is normalized (spaces removed, upper case) and
/// validated: 15 to 34 characters, two letter country, two check digits and a mod 97 check equal to 1.
/// </summary>
public sealed record Iban : IValueObject
{
    public const int MinLength = 15;
    public const int MaxLength = 34;

    private const int Modulus = 97;

    private Iban(string value) => Value = value;

    /// <summary>Normalized IBAN without spaces.</summary>
    public string Value { get; }

    /// <summary>Two letter ISO 3166 country code.</summary>
    public string CountryCode => Value[..2];

    /// <summary>Two check digits.</summary>
    public string CheckDigits => Value.Substring(2, 2);

    /// <summary>Validates and wraps an IBAN. Spaces are ignored and letters are upper-cased.</summary>
    public static Iban Of(string? value) =>
        TryParse(value, out var iban)
            ? iban
            : throw new BusinessException(ErrorCatalog.ValidationError, "IBAN must be a valid ISO 13616 identifier");

    public static bool TryParse(string? value, out Iban iban)
    {
        iban = null!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = Normalize(value);
        if (normalized.Length is < MinLength or > MaxLength || !HasValidShape(normalized) || Remainder(normalized) != 1)
        {
            return false;
        }

        iban = new Iban(normalized);
        return true;
    }

    /// <summary>Builds a valid IBAN from a country code and a BBAN by computing the check digits.</summary>
    public static Iban FromBban(string country, string bban)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(country);
        ArgumentException.ThrowIfNullOrWhiteSpace(bban);
        var upperCountry = country.ToUpperInvariant();
        var upperBban = Normalize(bban);
        var checkDigits = Modulus + 1 - ModOf(upperBban + upperCountry + "00");
        return Of(string.Create(CultureInfo.InvariantCulture, $"{upperCountry}{checkDigits:00}{upperBban}"));
    }

    public override string ToString() => Value;

    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (!char.IsWhiteSpace(character))
            {
                builder.Append(char.ToUpperInvariant(character));
            }
        }

        return builder.ToString();
    }

    private static bool HasValidShape(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            var valid = i switch
            {
                < 2 => char.IsAsciiLetterUpper(character),
                < 4 => char.IsAsciiDigit(character),
                _ => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character),
            };
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Mod 97 of the rearranged identifier (first four characters moved to the end, letters A=10 ... Z=35).</summary>
    private static int Remainder(string value) =>
        ModOf(value.Length < 4 ? value : string.Concat(value.AsSpan(4), value.AsSpan(0, 4)));

    /// <summary>Mod 97 of a digit/letter string read as a number (letters A=10 ... Z=35).</summary>
    private static int ModOf(string rearranged)
    {
        var remainder = 0;
        foreach (var character in rearranged)
        {
            var digits = char.IsAsciiDigit(character) ? character - '0' : character - 'A' + 10;
            remainder = digits < 10 ? ((remainder * 10) + digits) % Modulus : ((remainder * 100) + digits) % Modulus;
        }

        return remainder;
    }
}
