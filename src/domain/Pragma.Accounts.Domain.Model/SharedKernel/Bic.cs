using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Domain.Model.SharedKernel;

/// <summary>
/// Business Identifier Code (ISO 9362): 8 or 11 characters, pattern ^[A-Z]{4}[A-Z]{2}[A-Z0-9]{2}([A-Z0-9]{3})?$.
/// Input is trimmed and upper-cased before validation.
/// </summary>
public sealed record Bic : IValueObject
{
    public const int ShortLength = 8;
    public const int LongLength = 11;

    private Bic(string value) => Value = value;

    public string Value { get; }

    public static Bic Of(string? value) =>
        TryParse(value, out var bic)
            ? bic
            : throw new BusinessException(ErrorCatalog.ValidationError, "BIC must be a valid ISO 9362 identifier");

    public static bool TryParse(string? value, out Bic bic)
    {
        bic = null!;
        var normalized = value?.Trim().ToUpperInvariant();
        if (normalized is null || normalized.Length is not (ShortLength or LongLength) || !HasValidShape(normalized))
        {
            return false;
        }

        bic = new Bic(normalized);
        return true;
    }

    public override string ToString() => Value;

    private static bool HasValidShape(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            var valid = i < 6 ? char.IsAsciiLetterUpper(character) : char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character);
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }
}
