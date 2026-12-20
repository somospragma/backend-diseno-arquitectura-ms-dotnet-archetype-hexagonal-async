using System.Buffers.Text;
using System.Text;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.Sensitive;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>Body of create (POST) and replace (PUT).</summary>
public sealed record AccountRequest(string? HolderName, string? Email, string? AccountType, decimal? Balance, string? Status = null);

/// <summary>Body of a partial update (PATCH): only the present fields are applied.</summary>
public sealed record AccountPatchRequest(string? HolderName, string? Email, string? AccountType, decimal? Balance, string? Status);

/// <summary>Body of a search (HTTP QUERY method).</summary>
public sealed record AccountSearchRequest(string? Status, string? AccountType, string? HolderName);

/// <summary>Public representation of an account. The e-mail is masked by the [Sensitive] JSON modifier.</summary>
public sealed record AccountResponse(
    string Id,
    string HolderName,
    [property: Sensitive(SensitiveClassification.Pii, MaskingStrategy.Email)] string Email,
    string AccountType,
    decimal Balance,
    string Status,
    DateTimeOffset CreatedAt);

/// <summary>A page of results. Pass NextCursor as the cursor query parameter to get the next page.</summary>
public sealed record PageResponse<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record CreditScoreResponse(string AccountId, int Score, string Rating);

internal static class AccountRestMapper
{
    public static NewAccount ToNewAccount(AccountRequest request) =>
        new(request.HolderName!.Trim(), request.Email!.Trim(), request.AccountType!.Trim(), request.Balance ?? 0m);

    public static AccountChanges ToChanges(AccountRequest request) => new(
        request.HolderName!.Trim(),
        request.Email!.Trim(),
        request.AccountType!.Trim(),
        request.Balance ?? 0m,
        string.IsNullOrWhiteSpace(request.Status) ? AccountStatusCodes.Active : request.Status);

    public static AccountPatch ToDomain(AccountPatchRequest request) =>
        new(request.HolderName?.Trim(), request.Email?.Trim(), request.AccountType?.Trim(), request.Balance, request.Status);

    public static AccountSearchCriteria ToDomain(AccountSearchRequest request) =>
        new(request.Status, request.AccountType, request.HolderName);

    public static AccountResponse ToResponse(Account account) => new(
        account.Id.Value,
        account.HolderName,
        account.Email.Value,
        account.AccountType,
        account.Balance.Amount,
        account.Status.ToCode(),
        account.CreatedAt);

    public static PageResponse<AccountResponse> ToResponse(Page<Account> page) =>
        new(page.Items.Select(ToResponse).ToList(), page.NextCursor is null ? null : Cursor.Encode(page.NextCursor));

    public static CreditScoreResponse ToResponse(CreditScore score) => new(score.AccountId, score.Score, score.Rating);
}

/// <summary>Opaque pagination cursor: the base64url of the last id of the previous page.</summary>
internal static class Cursor
{
    public static string Encode(string lastId) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(lastId));

    public static string? Decode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
        }
        catch (FormatException)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, "The cursor is not valid");
        }
    }
}

/// <summary>Explicit input validation: per-field errors for the ValidationProblem response.</summary>
internal static partial class RequestValidator
{
    /// <summary>Allowlist for names: letters (any script), combining marks, digits, space and . , ' - characters.</summary>
    [GeneratedRegex(@"^[\p{L}\p{M}0-9 .,'\u2019\-]+$", RegexOptions.None, 1000)]
    private static partial Regex NameAllowlist();
    /// <summary>Allowlist for account types: an identifier such as SAVINGS or CHECKING_PLUS.</summary>
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_\-]*$", RegexOptions.None, 1000)]
    private static partial Regex TypeAllowlist();

    private const int MaxNameLength = Account.MaxHolderNameLength;
    private const int MaxTypeLength = Account.MaxAccountTypeLength;

    public static Dictionary<string, string[]> Validate(AccountRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        Required(errors, "holderName", request.HolderName, MaxNameLength, NameAllowlist());
        Required(errors, "accountType", request.AccountType, MaxTypeLength, TypeAllowlist());
        if (string.IsNullOrWhiteSpace(request.Email))
        {
            errors["email"] = ["is required"];
        }
        else
        {
            Email(errors, request.Email);
        }

        Balance(errors, request.Balance);
        Status(errors, request.Status);
        return errors;
    }

    public static Dictionary<string, string[]> Validate(AccountPatchRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.HolderName is { Length: > MaxNameLength })
        {
            errors["holderName"] = [$"must be at most {MaxNameLength} characters"];
        }

        if (request.AccountType is { Length: > MaxTypeLength })
        {
            errors["accountType"] = [$"must be at most {MaxTypeLength} characters"];
        }

        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            Email(errors, request.Email);
        }

        Balance(errors, request.Balance);
        Status(errors, request.Status);
        return errors;
    }

    private static void Required(Dictionary<string, string[]> errors, string field, string? value, int maxLength, Regex allowlist)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[field] = ["is required"];
            return;
        }

        Optional(errors, field, value, maxLength, allowlist);
    }

    private static void Optional(Dictionary<string, string[]> errors, string field, string? value, int maxLength, Regex allowlist)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            errors[field] = [$"must be at most {maxLength} characters"];
        }
        else if (!allowlist.IsMatch(trimmed))
        {
            errors[field] = ["contains characters that are not allowed"];
        }
    }

    private static void Email(Dictionary<string, string[]> errors, string email)
    {
        if (!EmailAddress.TryParse(email, out _))
        {
            errors["email"] = ["must be a valid email address"];
        }
    }

    private static void Balance(Dictionary<string, string[]> errors, decimal? balance)
    {
        if (balance is < 0)
        {
            errors["balance"] = ["must be greater than or equal to 0"];
        }
        else if (balance is { } amount && decimal.Round(amount, Money.MaxScale) != amount)
        {
            errors["balance"] = [$"must have at most {Money.MaxScale} decimals"];
        }
    }

    private static void Status(Dictionary<string, string[]> errors, string? status)
    {
        if (!string.IsNullOrWhiteSpace(status) && !AccountStatusCodes.IsValid(status))
        {
            errors["status"] = [$"must be one of {AccountStatusCodes.Active}, {AccountStatusCodes.Inactive}, {AccountStatusCodes.Blocked}"];
        }
    }
}
