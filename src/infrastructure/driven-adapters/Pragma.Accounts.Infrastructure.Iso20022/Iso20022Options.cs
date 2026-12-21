using System.ComponentModel.DataAnnotations;

namespace Pragma.Accounts.Infrastructure.Iso20022;

/// <summary>Settings of the ISO 20022 adapter (section "Iso20022"). Validated at startup.</summary>
public sealed class Iso20022Options
{
    /// <summary>Name of the configuration section.</summary>
    public const string Section = "Iso20022";

    /// <summary>camt.053.001 version to emit: "13" (default) or "08" (CBPR+ clients).</summary>
    [Required]
    [RegularExpression(Camt053Schema.VersionPattern, ErrorMessage = "Iso20022:Camt053Version must be '13' or '08'.")]
    public string Camt053Version { get; set; } = Camt053Schema.DefaultVersion;
}
