using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>Settings of the PostgreSQL adapter (section "Persistence"). Validated at startup.</summary>
public sealed class PersistenceOptions : IValidatableObject
{
    public const string Section = "Persistence";

    /// <summary>Npgsql "Maximum Pool Size": upper bound of connections per instance (bulkhead for the database).</summary>
    [Range(1, 500)]
    public int MaxPoolSize { get; set; } = 50;

    /// <summary>Npgsql "Minimum Pool Size": connections kept warm.</summary>
    [Range(0, 100)]
    public int MinPoolSize { get; set; } = 5;

    /// <summary>Seconds before a command is cancelled (Npgsql CommandTimeout).</summary>
    [Range(1, 300)]
    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>Seconds to wait for a connection from the pool or a new connection.</summary>
    [Range(1, 120)]
    public int ConnectionTimeoutSeconds { get; set; } = 15;

    /// <summary>Retries of transient failures (EnableRetryOnFailure).</summary>
    [Range(0, 10)]
    public int MaxRetryCount { get; set; } = 3;

    /// <summary>Size of the DbContext pool.</summary>
    [Range(1, 1024)]
    public int DbContextPoolSize { get; set; } = 128;

    /// <summary>Applies pending EF Core migrations at startup. Intended for local development only.</summary>
    public bool MigrateOnStartup { get; set; }

    /// <summary>How long an Idempotency-Key keeps returning the stored response.</summary>
    [Range(typeof(TimeSpan), "00:01:00", "7.00:00:00")]
    public TimeSpan IdempotencyTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Repository of the Account aggregate: Postgres (default) or Cosmos (profile cosmos, see docs/profiles.md).</summary>
    [RegularExpression("^(Postgres|Cosmos)$", ErrorMessage = "Provider must be Postgres or Cosmos")]
    public string Provider { get; set; } = "Postgres";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MinPoolSize > MaxPoolSize)
        {
            yield return new ValidationResult("MinPoolSize cannot exceed MaxPoolSize", [nameof(MinPoolSize)]);
        }
    }
}

public static class PersistenceServiceCollectionExtensions
{
    /// <summary>
    /// Registers PostgreSQL (EF Core + Npgsql): account repository, unit of work, transactional outbox, idempotency
    /// store and the readiness check. Pool, timeouts and retries come from <see cref="PersistenceOptions"/>.
    /// </summary>
    public static IServiceCollection AddPostgresPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = configuration.GetConnectionString("Accounts");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Missing required configuration 'ConnectionStrings:Accounts'");
        }

        services.AddOptions<PersistenceOptions>()
            .Bind(configuration.GetSection(PersistenceOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        var settings = configuration.GetSection(PersistenceOptions.Section).Get<PersistenceOptions>() ?? new PersistenceOptions();

        services.AddDbContextPool<AccountsDbContext>(
            options => options.UseNpgsql(
                BuildConnectionString(connectionString, settings),
                npgsql =>
                {
                    npgsql.CommandTimeout(settings.CommandTimeoutSeconds);
                    if (settings.MaxRetryCount > 0)
                    {
                        npgsql.EnableRetryOnFailure(settings.MaxRetryCount);
                    }
                }),
            settings.DbContextPoolSize);
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IAccountRepository, EfAccountRepository>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IEventPublisher, OutboxEventPublisher>();
        services.AddScoped<IOutboxStore, EfOutboxStore>();
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();
        services.AddScoped<IProcessedMessageStore, EfProcessedMessageStore>();
        services.AddHealthChecks().AddDbContextCheck<AccountsDbContext>("postgres", tags: ["ready"]);
        return services;
    }

    /// <summary>Applies the versioned EF Core migrations (development convenience; production applies the migration bundle).</summary>
    public static async Task MigratePersistenceAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildConnectionString(string connectionString, PersistenceOptions settings)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            MaxPoolSize = settings.MaxPoolSize,
            MinPoolSize = settings.MinPoolSize,
            CommandTimeout = settings.CommandTimeoutSeconds,
            Timeout = settings.ConnectionTimeoutSeconds,
        };
        return builder.ConnectionString;
    }
}

/// <summary>Runs state change and outbox insert atomically, honoring the retrying execution strategy.</summary>
internal sealed class EfUnitOfWork(AccountsDbContext db) : IUnitOfWork
{
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        return DbGuard.RunAsync(() =>
        {
            var strategy = db.Database.CreateExecutionStrategy();
            return strategy.ExecuteAsync(
                async token =>
                {
                    // A retry replays the whole action: start from a clean tracker.
                    db.ChangeTracker.Clear();
                    await using var transaction = await db.Database.BeginTransactionAsync(token).ConfigureAwait(false);
                    var result = await action(token).ConfigureAwait(false);
                    await transaction.CommitAsync(token).ConfigureAwait(false);
                    return result;
                },
                cancellationToken);
        });
    }
}

/// <summary>Used only by the EF Core tooling (dotnet ef migrations add / bundle).</summary>
internal sealed class AccountsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<AccountsDbContext>
{
    public AccountsDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Accounts")
            ?? "Host=design-time;Database=accounts_design;Username=design";
        var options = new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(connectionString).Options;
        return new AccountsDbContext(options);
    }
}
