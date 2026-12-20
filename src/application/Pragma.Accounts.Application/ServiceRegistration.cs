using Azure.Monitor.OpenTelemetry.AspNetCore;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
//#if (consumer)
using Pragma.Accounts.Infrastructure.Consumer; // profile:consumer
//#endif
//#if (cosmos)
using Pragma.Accounts.Infrastructure.Cosmos; // profile:cosmos
//#endif
using Pragma.Accounts.Infrastructure.Cache;
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Infrastructure.Helpers;
//#if (iso20022)
using Pragma.Accounts.Infrastructure.Iso20022; // profile:iso20022
//#endif
using Pragma.Accounts.Infrastructure.Messaging;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Application;

/// <summary>Wiring of use cases and adapters. The app fails at startup when required configuration is missing or invalid.</summary>
public static class ServiceRegistration
{
    public const string ServiceName = "pragma-accounts";

    public static IServiceCollection AddAccountsUseCases(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<CreateAccountUseCase>();
        services.AddScoped<GetAccountUseCase>();
        services.AddScoped<ListAccountsUseCase>();
        services.AddScoped<UpdateAccountUseCase>();
        services.AddScoped<PatchAccountUseCase>();
        services.AddScoped<DeleteAccountUseCase>();
        services.AddScoped<SearchAccountsUseCase>();
        services.AddScoped<GetCreditScoreUseCase>();
        return services;
    }

    /// <summary>
    /// Every adapter is optional: removing its project reference and its line here removes the capability.
    /// Persistence also hosts the transactional outbox; Messaging is the broker the dispatcher publishes to.
    /// </summary>
    public static IServiceCollection AddAccountsAdapters(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddPostgresPersistence(configuration);
        //#if (cosmos)
        services.AddCosmosAccountRepository(configuration); // profile:cosmos (active only with Persistence:Provider=Cosmos)
        //#endif
        services.AddRedisAccountCache(configuration);
        services.AddServiceBusEventBroker(configuration);
        services.AddHttpCreditScoreGateway(configuration).AddCorrelationIdPropagation();
        services.AddOutboxDispatcher(configuration);
        //#if (iso20022)
        services.AddIso20022BalanceStatements(configuration); // profile:iso20022
        //#endif
        //#if (consumer)
        services.AddAccountEventConsumer(configuration); // profile:consumer (active only with Consumer:Enabled=true)
        //#endif
        return services;
    }

    /// <summary>
    /// OpenTelemetry traces and metrics (runtime, HTTP, database pool and business meters). Exports to Azure
    /// Monitor when APPLICATIONINSIGHTS_CONNECTION_STRING is set and to OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set.
    /// </summary>
    public static IServiceCollection AddAccountsObservability(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
        var azureMonitor = !string.IsNullOrWhiteSpace(connectionString);
        var otel = services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService(ServiceName));
        if (azureMonitor)
        {
            // The distro already instruments ASP.NET Core and HttpClient.
            otel.UseAzureMonitor(options => options.ConnectionString = connectionString);
        }

        otel.WithTracing(tracing =>
        {
            if (!azureMonitor)
            {
                tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation();
            }

            tracing.AddSource("Npgsql");
        });
        otel.WithMetrics(metrics =>
        {
            if (!azureMonitor)
            {
                metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation();
            }

            // Saturation: GC, thread pool, exceptions (runtime) and the Npgsql connection pool / EF Core meters.
            metrics.AddRuntimeInstrumentation()
                .AddMeter(AccountMetrics.MeterName, "Pragma.Accounts.Consumer", "Npgsql", "Microsoft.EntityFrameworkCore");
        });
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            otel.UseOtlpExporter();
        }

        return services;
    }

    private static void AddOutboxDispatcher(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OutboxOptions>()
            .Bind(configuration.GetSection(OutboxOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        var options = configuration.GetSection(OutboxOptions.Section).Get<OutboxOptions>() ?? new OutboxOptions();
        services.AddSingleton(new OutboxPolicy(options.BatchSize, options.MaxAttempts, options.BaseDelay, options.MaxDelay));
        services.AddScoped<DispatchOutboxUseCase>();
        if (options.DispatcherEnabled)
        {
            services.AddHostedService<OutboxDispatcherService>();
        }
    }
}
