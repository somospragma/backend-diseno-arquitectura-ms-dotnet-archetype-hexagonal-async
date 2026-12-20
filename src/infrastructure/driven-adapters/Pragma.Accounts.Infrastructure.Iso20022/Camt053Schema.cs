namespace Pragma.Accounts.Infrastructure.Iso20022;

/// <summary>
/// One supported version of the ISO 20022 camt.053.001.xx message (BankToCustomerStatement). The mapper and the XSD validator
/// are written once and parametrized by the namespace of the version: the fields of the subset are structurally identical in
/// camt.053.001.13 (default) and camt.053.001.08 (CBPR+ clients).
/// </summary>
internal sealed class Camt053Schema
{
    /// <summary>Version used when <c>Iso20022:Camt053Version</c> is not configured.</summary>
    public const string DefaultVersion = "13";

    /// <summary>Allowed values of <c>Iso20022:Camt053Version</c> as a regular expression.</summary>
    public const string VersionPattern = "^(13|08)$";

    private Camt053Schema(string version) => Version = version;

    /// <summary>camt.053.001.13, the default version.</summary>
    public static Camt053Schema V13 { get; } = new("13");

    /// <summary>camt.053.001.08, kept for CBPR+ clients.</summary>
    public static Camt053Schema V08 { get; } = new("08");

    /// <summary>Two digit version suffix: "13" or "08".</summary>
    public string Version { get; }

    /// <summary>Message identifier, for example camt.053.001.13.</summary>
    public string MessageName => $"camt.053.001.{Version}";

    /// <summary>XML namespace of the message.</summary>
    public string Namespace => $"urn:iso:std:iso:20022:tech:xsd:{MessageName}";

    /// <summary>File name of the official XSD.</summary>
    public string XsdFileName => $"{MessageName}.xsd";

    /// <summary>Path of the official XSD relative to the repository root.</summary>
    public string XsdRelativePath => $"contracts/iso20022/{XsdFileName}";

    /// <summary>Returns the schema of a configured version ("13" or "08"); any other value is rejected.</summary>
    public static Camt053Schema Of(string? version) => version switch
    {
        "13" => V13,
        "08" => V08,
        _ => throw new ArgumentException($"Unsupported camt.053 version '{version}'. Allowed values: 13, 08.", nameof(version)),
    };
}
