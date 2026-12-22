using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Ports.Accounts;
using StackExchange.Redis;

namespace Pragma.Accounts.Infrastructure.Cache;

/// <summary>Settings of the Redis cache adapter (section "Cache"). Validated at startup.</summary>
public sealed class CacheOptions
{
    public const string Section = "Cache";

    /// <summary>Lifetime of each entry.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Milliseconds allowed to establish the Redis connection.</summary>
    [Range(100, 60000)]
    public int ConnectTimeoutMs { get; set; } = 3000;

    /// <summary>Milliseconds allowed for a synchronous Redis operation.</summary>
    [Range(100, 60000)]
    public int SyncTimeoutMs { get; set; } = 1000;

    /// <summary>Milliseconds allowed for an asynchronous Redis operation.</summary>
    [Range(100, 60000)]
    public int AsyncTimeoutMs { get; set; } = 1000;
}

/// <summary>Cache representation of an account: the cache owns its serialization format.</summary>
internal sealed record CachedAccount(
    string Id,
    string HolderName,
    string Email,
    string AccountType,
    decimal Balance,
    string Status,
    DateTimeOffset CreatedAt,
    string OwnerId,
    string? Revision)
{
    public static CachedAccount From(Versioned<Account> stored)
    {
        var account = stored.Value;
        return new(
        account.Id.Value,
        account.HolderName,
        account.Email.Value,
        account.AccountType,
        account.Balance.Amount,
        account.Status.ToCode(),
        account.CreatedAt,
        account.OwnerId,
        stored.Revision.Value);
    }

    /// <summary>Null for an entry written without a revision (older format): the caller treats it as a miss.</summary>
    public Versioned<Account>? ToDomain() => string.IsNullOrWhiteSpace(Revision)
        ? null
        : new(
            Account.Restore(Id, HolderName, Email, AccountType, Balance, Status, CreatedAt, OwnerId, null),
            new Pragma.Accounts.Domain.Ports.Accounts.Revision(Revision));
}

/// <summary>
/// Cache-aside over IDistributedCache (Azure Cache for Redis). If the cache fails the error is
/// logged and the operation continues: the cache must never bring down a business operation.
/// </summary>
internal sealed partial class DistributedAccountCache(
    IDistributedCache cache,
    IOptions<CacheOptions> options,
    ILogger<DistributedAccountCache> logger) : ICacheGateway
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<Versioned<Account>?> GetAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await cache.GetAsync(Key(id), cancellationToken).ConfigureAwait(false);
            return bytes is null ? null : JsonSerializer.Deserialize<CachedAccount>(bytes, Json)?.ToDomain();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheFailure(logger, "get", ex);
            return null;
        }
    }

    public async Task SetAsync(Versioned<Account> account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(CachedAccount.From(account), Json);
            var entry = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = options.Value.Ttl };
            await cache.SetAsync(Key(account.Value.Id.Value), bytes, entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheFailure(logger, "set", ex);
        }
    }

    public async Task EvictAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            await cache.RemoveAsync(Key(id), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheFailure(logger, "evict", ex);
        }
    }

    internal static string Key(string id) => $"accounts:{id}";

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cache operation '{Operation}' failed; continuing without cache")]
    private static partial void LogCacheFailure(ILogger logger, string operation, Exception exception);
}

/// <summary>Readiness: a round trip to Redis through IDistributedCache.</summary>
internal sealed class RedisHealthCheck(IDistributedCache cache) : IHealthCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            await cache.GetAsync("health-probe", timeout.Token).ConfigureAwait(false);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("Redis is not reachable", ex);
        }
    }
}

public static class CacheServiceCollectionExtensions
{
    /// <summary>Registers Azure Cache for Redis as the distributed cache of accounts, with explicit timeouts.</summary>
    public static IServiceCollection AddRedisAccountCache(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = configuration.GetConnectionString("Redis");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Missing required configuration 'ConnectionStrings:Redis'");
        }

        services.AddOptions<CacheOptions>()
            .Bind(configuration.GetSection(CacheOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddOptions<RedisCacheOptions>().Configure<IOptions<CacheOptions>>((redis, cacheOptions) =>
        {
            var settings = cacheOptions.Value;
            var configurationOptions = ConfigurationOptions.Parse(connectionString);
            configurationOptions.ConnectTimeout = settings.ConnectTimeoutMs;
            configurationOptions.SyncTimeout = settings.SyncTimeoutMs;
            configurationOptions.AsyncTimeout = settings.AsyncTimeoutMs;
            configurationOptions.AbortOnConnectFail = false;
            redis.ConfigurationOptions = configurationOptions;
            redis.InstanceName = "pragma-accounts:";
        });
        services.AddStackExchangeRedisCache(_ => { });
        services.AddSingleton<ICacheGateway, DistributedAccountCache>();
        services.AddHealthChecks().AddCheck<RedisHealthCheck>("redis", tags: ["ready"]);
        return services;
    }
}
