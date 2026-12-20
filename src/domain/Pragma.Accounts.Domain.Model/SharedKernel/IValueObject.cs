namespace Pragma.Accounts.Domain.Model.SharedKernel;

#pragma warning disable CA1040 // Marker interface by design: the architecture tests discover the value objects through it.
/// <summary>
/// Marker of the value objects: immutable, validated on construction and compared by value.
/// Implementations are sealed records without public setters (enforced by the architecture tests).
/// </summary>
public interface IValueObject
{
}
#pragma warning restore CA1040
