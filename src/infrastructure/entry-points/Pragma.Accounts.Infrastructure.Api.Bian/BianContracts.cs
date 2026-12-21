using System.Text.Json.Serialization;
using Pragma.Accounts.Domain.Model.Sensitive;

namespace Pragma.Accounts.Infrastructure.Api.Bian;

// Subset of the BIAN v14 CurrentAccount schemas used by the example. Property names are the exact names of
// contracts/bian/CurrentAccount.yaml (the contract test compares them against the official schema).

/// <summary>BIAN AccountIdentification: the current account number. Account carries the account id; Name the holder name.</summary>
public sealed record AccountIdentificationDto(
    [property: JsonPropertyName("Account"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Account,
    [property: JsonPropertyName("IBAN"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Iban,
    [property: JsonPropertyName("Name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name);

/// <summary>BIAN ItemInventory: reference to the primary party. The example carries the contact e-mail (personal data).</summary>
public sealed record ItemInventoryDto(
    [property: JsonPropertyName("ItemInventoryType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: Sensitive(SensitiveClassification.Pii, MaskingStrategy.Email)]
    string? ItemInventoryType);

/// <summary>BIAN Currentaccounttypevalues (for example PersonalCurrentAccount).</summary>
public sealed record AccountTypeDto(
    [property: JsonPropertyName("Currentaccounttypevalues"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value);

/// <summary>BIAN Accountstatustypevalues: Enabled, Disabled, Deleted, Proforma or Pending.</summary>
public sealed record AccountStatusDto(
    [property: JsonPropertyName("Accountstatustypevalues"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value);

/// <summary>BIAN Balance. The official schema has no amount field: the example carries the amount in AssetHolding.</summary>
public sealed record BalanceDto(
    [property: JsonPropertyName("AssetHolding"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssetHolding,
    [property: JsonPropertyName("CreditDebitIndicator"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreditDebitIndicator);

/// <summary>
/// Body and response of the four CurrentAccountFacility operations (Initiate, Update, Control, Retrieve share the
/// same property set in the official schemas).
/// </summary>
public sealed record CurrentAccountFacilityDto(
    [property: JsonPropertyName("CurrentAccountNumber"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AccountIdentificationDto? CurrentAccountNumber,
    [property: JsonPropertyName("CustomerReference"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItemInventoryDto? CustomerReference,
    [property: JsonPropertyName("AccountType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AccountTypeDto? AccountType,
    [property: JsonPropertyName("AccountCurrency"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountCurrency,
    [property: JsonPropertyName("AccountBalance"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BalanceDto? AccountBalance,
    [property: JsonPropertyName("AccountStatus"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AccountStatusDto? AccountStatus);
