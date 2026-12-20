using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>Settings of the Cosmos DB adapter (section "Cosmos"). Validated at startup when Persistence:Provider is Cosmos.</summary>
public sealed class CosmosOptions
{
    public const string Section = "Cosmos";

    /// <summary>Account endpoint, e.g. https://my-account.documents.azure.com:443/. Authenticates with DefaultAzureCredential (managed identity).</summary>
    [Required]
    [Url]
    public string Endpoint { get; set; } = string.Empty;

    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string DatabaseName { get; set; } = string.Empty;

    /// <summary>Container with partition key /id.</summary>
    [Required]
    [StringLength(255, MinimumLength = 1)]
    public string ContainerName { get; set; } = "accounts";
}

public static class CosmosServiceCollectionExtensions
{
    public const string ProviderKey = "Persistence:Provider";
    public const string ProviderName = "Cosmos";

    // profile:cosmos
    /// <summary>
    /// Replaces the account repository with the Cosmos one when <c>Persistence:Provider</c> is <c>Cosmos</c>; with any other
    /// value it does nothing. The outbox, the idempotency store and the unit of work stay on PostgreSQL: the aggregate write
    /// and the outbox write are NOT atomic in this combination (see docs/profiles.md, gap MSG-BP-005).
    /// </summary>
    public static IServiceCollection AddCosmosAccountRepository(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!string.Equals(configuration[ProviderKey], ProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return services;
        }

        services.AddOptions<CosmosOptions>()
            .Bind(configuration.GetSection(CosmosOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton(sp => CreateContainer(sp.GetRequiredService<IOptions<CosmosOptions>>().Value));
        services.AddSingleton<IAccountDocumentStore, CosmosAccountDocumentStore>();
        services.RemoveAll<IAccountRepository>();
        services.AddScoped<IAccountRepository, CosmosAccountRepository>();
        return services;
    }

    [ExcludeFromCodeCoverage(Justification = "Creates the Cosmos client: it needs a real account.")]
    private static Container CreateContainer(CosmosOptions options)
    {
        var client = new CosmosClient(
            options.Endpoint,
            new DefaultAzureCredential(),
            new CosmosClientOptions { UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) });
        return client.GetContainer(options.DatabaseName, options.ContainerName);
    }
}
