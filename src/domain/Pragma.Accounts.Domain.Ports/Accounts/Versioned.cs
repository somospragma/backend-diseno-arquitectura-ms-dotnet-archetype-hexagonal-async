namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>
/// Opaque concurrency token of a stored aggregate. Only the persistence adapter that issued it knows what it holds;
/// the rest of the application stores it, compares it and sends it back.
/// </summary>
public readonly record struct Revision
{
    public Revision(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    public string Value { get; }
}

/// <summary>A stored aggregate together with the revision it was read at. The aggregate itself has no version.</summary>
public sealed record Versioned<T>(T Value, Revision Revision);
