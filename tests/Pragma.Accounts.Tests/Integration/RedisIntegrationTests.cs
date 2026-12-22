using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Cache;

namespace Pragma.Accounts.Tests.Integration;

/// <summary>The cache adapter against a real Redis: cache-aside round trip, eviction, TTL and readiness.</summary>
public sealed class RedisIntegrationTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private ServiceProvider _provider = null!;

    public ValueTask InitializeAsync()
    {
        Assert.SkipWhen(ContainerTests.Skip, ContainerTests.SkipReason);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRedisAccountCache(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Redis"] = redis.ConnectionString,
            ["Cache:Ttl"] = "00:00:02",
        }).Build());
        _provider = services.BuildServiceProvider();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task SetGetEvict_RoundTripsAnAccountThroughRedis()
    {
        var cache = _provider.GetRequiredService<ICacheGateway>();
        var account = TestData.Stored("redis-1", version: 3);

        await cache.SetAsync(account, _ct);
        var cached = await cache.GetAsync("redis-1", _ct);
        await cache.EvictAsync("redis-1", _ct);

        Assert.Equal("redis-1", cached!.Value.Id.Value);
        Assert.Equal(TestData.Rev(3), cached.Revision);
        Assert.Equal(TestData.OwnerId, cached.Value.OwnerId);
        Assert.Null(await cache.GetAsync("redis-1", _ct));
    }

    [Fact]
    public async Task Entries_ExpireAfterTheConfiguredTtl()
    {
        var cache = _provider.GetRequiredService<ICacheGateway>();
        await cache.SetAsync(TestData.Stored("redis-ttl"), _ct);

        await Task.Delay(TimeSpan.FromSeconds(3), _ct);

        Assert.Null(await cache.GetAsync("redis-ttl", _ct));
    }

    [Fact]
    public async Task ReadinessCheck_ReportsHealthyWhenRedisIsUp()
    {
        var registration = _provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Single(r => r.Name == "redis");
        var check = registration.Factory(_provider);

        var result = await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, _ct);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }
}
