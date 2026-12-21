using Pragma.Accounts.Domain.Model.Sensitive;

namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>Masking of sensitive data for logs and responses.</summary>
public static class DataMasker
{
    /// <summary>j***@domain.com: keeps the first letter and the domain.</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return string.Empty;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        return at <= 0 ? Full(email) : string.Concat(email.AsSpan(0, 1), "***", email.AsSpan(at));
    }

    /// <summary>****1234: keeps the last four characters.</summary>
    public static string MaskLastFour(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= 4 ? Full(value) : string.Concat("****", value.AsSpan(value.Length - 4));
    }

    public static string Full(string? value) => string.IsNullOrEmpty(value) ? string.Empty : "****";

    /// <summary>Applies the strategy declared by the [Sensitive] attribute.</summary>
    public static string Mask(string? value, MaskingStrategy strategy) => strategy switch
    {
        MaskingStrategy.Email => MaskEmail(value),
        MaskingStrategy.LastFour => MaskLastFour(value),
        _ => Full(value),
    };
}
