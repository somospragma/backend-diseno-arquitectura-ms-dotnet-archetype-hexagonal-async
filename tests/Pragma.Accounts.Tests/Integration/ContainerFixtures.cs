using Testcontainers.PostgreSql;
using Testcontainers.Redis;
namespace Pragma.Accounts.Tests.Integration;
/// <summary>
/// Switch of the container-based integration tests. Set SKIP_CONTAINER_TESTS=true (or 1) where Docker is not
/// available: the fixtures then never touch Docker and the integration tests are reported as skipped, not failed.
/// </summary>
public static class ContainerTests
{
    public const string SkipVariable = "SKIP_CONTAINER_TESTS";
    public const string SkipReason = "SKIP_CONTAINER_TESTS is set: Docker containers are not available";
    public static bool Skip => IsSkipValue(Environment.GetEnvironmentVariable(SkipVariable));
    /// <summary>True for "true" (any case) or "1".</summary>
    public static bool IsSkipValue(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1";
}
/// <summary>
/// Real PostgreSQL in a container (Testcontainers). Image tags are pinned to a patch version. The container is
/// only built and started when the tests are not skipped (SKIP_CONTAINER_TESTS).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public static bool Skip => ContainerTests.Skip;
    public string ConnectionString => _container?.GetConnectionString()
        ?? throw new InvalidOperationException(ContainerTests.SkipReason);
    public async ValueTask InitializeAsync()
    {
        if (Skip)
        {
            return;
        }
        _container = new PostgreSqlBuilder("postgres:17.6-alpine").Build();
        await _container.StartAsync();
    }
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
/// <summary>Real Redis in a container (Testcontainers), started only when the tests are not skipped.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private RedisContainer? _container;
    public string ConnectionString => _container?.GetConnectionString()
        ?? throw new InvalidOperationException(ContainerTests.SkipReason);
    public async ValueTask InitializeAsync()
    {
        if (ContainerTests.Skip)
        {
            return;
        }
        _container = new RedisBuilder("redis:7.4.6-alpine").Build();
        await _container.StartAsync();
    }
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
