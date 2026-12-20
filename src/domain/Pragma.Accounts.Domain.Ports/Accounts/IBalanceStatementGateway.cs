using Pragma.Accounts.Domain.Model.Accounts;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Emits a balance statement as a standard message (profile iso20022: camt.053). It returns the serialized message.</summary>
public interface IBalanceStatementGateway
{
    Task<string> EmitAsync(BalanceStatement statement, CancellationToken cancellationToken);
}
