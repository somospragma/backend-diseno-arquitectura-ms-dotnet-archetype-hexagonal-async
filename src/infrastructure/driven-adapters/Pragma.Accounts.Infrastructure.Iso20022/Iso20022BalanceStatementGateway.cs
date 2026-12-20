using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;
namespace Pragma.Accounts.Infrastructure.Iso20022;
/// <summary>Emits a balance statement as an ISO 20022 camt.053.001.xx message (serialized XML) of the configured version.</summary>
internal sealed class Iso20022BalanceStatementGateway(Camt053Mapper mapper, TimeProvider clock) : IBalanceStatementGateway
{
    public Task<string> EmitAsync(BalanceStatement statement, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var now = clock.GetUtcNow();
        // Max35Text: a 32 character UUID v7 without hyphens.
        var messageId = Guid.CreateVersion7(now).ToString("N");
        return Task.FromResult(mapper.ToXml(statement, messageId, now));
    }
}
public static class Iso20022ServiceCollectionExtensions
{
    // profile:iso20022
    /// <summary>
    /// Registers the camt.053 adapter as the <see cref="IBalanceStatementGateway"/>. The version comes from
    /// <c>Iso20022:Camt053Version</c> ("13" by default, "08" for CBPR+ clients) and is validated at startup.
    /// </summary>
    public static IServiceCollection AddIso20022BalanceStatements(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<Iso20022Options>()
            .Bind(configuration.GetSection(Iso20022Options.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provider => new Camt053Mapper(Camt053Schema.Of(provider.GetRequiredService<IOptions<Iso20022Options>>().Value.Camt053Version)));
        services.AddSingleton<IBalanceStatementGateway, Iso20022BalanceStatementGateway>();
        return services;
    }
}
