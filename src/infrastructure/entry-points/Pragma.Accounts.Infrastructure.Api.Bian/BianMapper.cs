using System.Globalization;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;

namespace Pragma.Accounts.Infrastructure.Api.Bian;

/// <summary>
/// Maps the BIAN DTOs to the REST request records of the entry point (so the same validation and use cases apply)
/// and the Account aggregate back to the BIAN representation. Mapping table: docs/bian.md.
/// </summary>
internal static class BianMapper
{
    public const string Credit = "CRDT";

    private const string StatusEnabled = "Enabled";
    private const string StatusDisabled = "Disabled";
    private const string StatusPending = "Pending";

    /// <summary>REST validation field name -> BIAN property path, so errors point at the BIAN contract.</summary>
    private static readonly Dictionary<string, string> FieldPaths = new(StringComparer.Ordinal)
    {
        ["holderName"] = "CurrentAccountNumber.Name",
        ["email"] = "CustomerReference.ItemInventoryType",
        ["accountType"] = "AccountType.Currentaccounttypevalues",
        ["balance"] = "AccountBalance.AssetHolding",
        ["status"] = "AccountStatus.Accountstatustypevalues",
    };

    public static (AccountRequest Request, Dictionary<string, string[]> Errors) ToInitiate(CurrentAccountFacilityDto? dto)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var balance = ParseBalance(dto?.AccountBalance, errors);
        var request = new AccountRequest(dto?.CurrentAccountNumber?.Name, dto?.CustomerReference?.ItemInventoryType, dto?.AccountType?.Value, balance);
        Merge(errors, RequestValidator.Validate(request));
        ValidateCurrency(dto?.AccountCurrency, errors);
        return (request, errors);
    }

    public static (AccountPatchRequest Request, Dictionary<string, string[]> Errors) ToUpdate(CurrentAccountFacilityDto? dto)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var balance = ParseBalance(dto?.AccountBalance, errors);
        var request = new AccountPatchRequest(dto?.CurrentAccountNumber?.Name, dto?.CustomerReference?.ItemInventoryType, dto?.AccountType?.Value, balance, null);
        Merge(errors, RequestValidator.Validate(request));
        ValidateCurrency(dto?.AccountCurrency, errors);
        return (request, errors);
    }

    public static (AccountPatchRequest Request, Dictionary<string, string[]> Errors) ToControl(CurrentAccountFacilityDto? dto)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var bianStatus = dto?.AccountStatus?.Value;
        string? status = null;
        if (string.IsNullOrWhiteSpace(bianStatus))
        {
            errors["AccountStatus.Accountstatustypevalues"] = ["is required"];
        }
        else if (!TryToStatusCode(bianStatus, out status))
        {
            errors["AccountStatus.Accountstatustypevalues"] = [$"must be one of {StatusEnabled}, {StatusDisabled}, {StatusPending}"];
        }

        return (new AccountPatchRequest(null, null, null, null, status), errors);
    }

    public static CurrentAccountFacilityDto ToDto(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new CurrentAccountFacilityDto(
            new AccountIdentificationDto(account.Id.Value, null, account.HolderName),
            new ItemInventoryDto(account.Email.Value),
            new AccountTypeDto(account.AccountType),
            null,
            new BalanceDto(account.Balance.Amount.ToString(CultureInfo.InvariantCulture), Credit),
            new AccountStatusDto(ToBianStatus(account.Status)));
    }

    /// <summary>Enabled = ACTIVE, Disabled = INACTIVE, Pending = BLOCKED (change pending approval). Deleted and Proforma are not supported.</summary>
    public static bool TryToStatusCode(string? bianStatus, out string? code)
    {
        code = bianStatus switch
        {
            StatusEnabled => AccountStatusCodes.Active,
            StatusDisabled => AccountStatusCodes.Inactive,
            StatusPending => AccountStatusCodes.Blocked,
            _ => null,
        };
        return code is not null;
    }

    public static string ToBianStatus(AccountStatus status) => status switch
    {
        AccountStatus.Active => StatusEnabled,
        AccountStatus.Inactive => StatusDisabled,
        AccountStatus.Blocked => StatusPending,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown account status"),
    };

    private static decimal? ParseBalance(BalanceDto? balance, Dictionary<string, string[]> errors)
    {
        var text = balance?.AssetHolding;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
        {
            return amount;
        }

        errors["AccountBalance.AssetHolding"] = ["must be a decimal number"];
        return null;
    }

    private static void ValidateCurrency(string? currency, Dictionary<string, string[]> errors)
    {
        if (!string.IsNullOrWhiteSpace(currency) && !CurrencyCode.TryParse(currency, out _))
        {
            errors["AccountCurrency"] = ["must be an active ISO 4217 currency code"];
        }
    }

    private static void Merge(Dictionary<string, string[]> target, Dictionary<string, string[]> restErrors)
    {
        foreach (var (field, messages) in restErrors)
        {
            target[FieldPaths.GetValueOrDefault(field, field)] = messages;
        }
    }
}

/// <summary>Maps the domain events to the BIAN AsyncAPI channels (contracts/bian/asyncapi/CurrentAccount.yaml).</summary>
internal static class BianEventMapper
{
    public const string CreatedChannel = "CurrentAccountFacility/Created";
    public const string UpdatedChannel = "CurrentAccountFacility/Updated";

    /// <summary>ACCOUNT_CREATED -> Created. ACCOUNT_UPDATED and ACCOUNT_DELETED -> Updated (BIAN models a deletion as an update to the Deleted status).</summary>
    public static string ChannelFor(string eventType) => eventType switch
    {
        AccountEventTypes.Created => CreatedChannel,
        AccountEventTypes.Updated or AccountEventTypes.Deleted => UpdatedChannel,
        _ => throw new ArgumentOutOfRangeException(nameof(eventType), eventType, "Unknown account event type"),
    };
}
