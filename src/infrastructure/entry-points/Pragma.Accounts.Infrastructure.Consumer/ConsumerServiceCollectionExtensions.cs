using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Consumer;

public static class ConsumerServiceCollectionExtensions
{
    // profile:consumer
    /// <summary>
    /// Registers the consumer worker. The options are always validated; the worker and its use case are only
    /// registered when <c>Consumer:Enabled</c> is true. Delete the project to remove the capability.
    /// </summary>
    public static IServiceCollection AddAccountEventConsumer(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<ConsumerOptions>()
            .Bind(configuration.GetSection(ConsumerOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        var enabled = configuration.GetSection(ConsumerOptions.Section).Get<ConsumerOptions>()?.Enabled ?? false;
        if (!enabled)
        {
            return services;
        }

        services.TryAddScoped<IAccountProjectionStore, LogOnlyAccountProjectionStore>();
        services.AddScoped<HandleAccountEventUseCase>();
        services.AddSingleton<AccountEventMessageProcessor>();
        services.AddHostedService<ServiceBusConsumerService>();
        return services;
    }
}
