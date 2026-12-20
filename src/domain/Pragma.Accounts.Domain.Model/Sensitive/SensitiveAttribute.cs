namespace Pragma.Accounts.Domain.Model.Sensitive;

/// <summary>Classification of the sensitive data.</summary>
public enum SensitiveClassification
{
    Pii,
    Financial,
    Secret,
}

/// <summary>Masking strategy applied to logs and responses.</summary>
public enum MaskingStrategy
{
    Full,
    Email,
    LastFour,
}

/// <summary>Marks a property as sensitive data. It is enforced by the JSON modifier and the log scrubber in the Helpers project and listed in docs/sensitive-data-catalog.md.</summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class SensitiveAttribute(SensitiveClassification classification, MaskingStrategy strategy) : Attribute
{
    public SensitiveClassification Classification { get; } = classification;

    public MaskingStrategy Strategy { get; } = strategy;
}
