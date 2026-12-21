namespace Pragma.Accounts.Tests.Integration;
/// <summary>The SKIP_CONTAINER_TESTS switch: "true" (any case) and "1" skip, anything else runs the container tests.</summary>
public sealed class ContainerSwitchTests
{
    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("True", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSkipValue_AcceptsTrueAndOne(string? value, bool expected) =>
        Assert.Equal(expected, ContainerTests.IsSkipValue(value));
    [Fact]
    public async Task Fixtures_WhenSkipped_DoNotStartAnyContainer_AndRefuseToHandOutAConnectionString()
    {
        if (!ContainerTests.Skip)
        {
            Assert.Skip("Only meaningful with SKIP_CONTAINER_TESTS=true: it checks that the fixtures never touch Docker then.");
        }
        var postgres = new PostgresFixture();
        var redis = new RedisFixture();
        await postgres.InitializeAsync();
        await redis.InitializeAsync();
        Assert.Throws<InvalidOperationException>(() => postgres.ConnectionString);
        Assert.Throws<InvalidOperationException>(() => redis.ConnectionString);
        await postgres.DisposeAsync();
        await redis.DisposeAsync();
    }
}
