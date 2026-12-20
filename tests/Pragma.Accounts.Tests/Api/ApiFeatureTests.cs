using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Api;

namespace Pragma.Accounts.Tests.Api;

public sealed class CorsFactory : AccountsApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Cors:AllowedOrigins:0"] = "https://app.example.com",
    };
}

public sealed class CorsTests(CorsFactory factory) : IClassFixture<CorsFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private async Task<HttpResponseMessage> Preflight(string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, AccountEndpoints.BasePath);
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,idempotency-key");
        return await factory.CreateClient().SendAsync(request, _ct);
    }

    [Fact]
    public async Task AllowedOrigin_GetsExplicitHeaders_NeverAWildcard()
    {
        var response = await Preflight("https://app.example.com");

        Assert.Equal("https://app.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("POST", response.Headers.GetValues("Access-Control-Allow-Methods").Single(), StringComparison.Ordinal);
        Assert.Contains("Idempotency-Key", response.Headers.GetValues("Access-Control-Allow-Headers").Single(), StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task UnknownOrigin_GetsNoCorsHeaders() =>
        Assert.False((await Preflight("https://evil.example.com")).Headers.Contains("Access-Control-Allow-Origin"));

    [Fact]
    public async Task ActualRequest_ExposesTheOperationalHeaders_ToTheAllowedOrigin()
    {
        var client = factory.CreateOwnerClient();
        client.DefaultRequestHeaders.Add("Origin", "https://app.example.com");

        var response = await client.GetAsync(AccountEndpoints.BasePath, _ct);

        Assert.Equal("https://app.example.com", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("ETag", response.Headers.GetValues("Access-Control-Expose-Headers").Single(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("not-a-url")]
    [InlineData("https://app.example.com/path")]
    [InlineData("ftp://files.example.com")]
    public void Settings_RejectWildcardsAndMalformedOrigins(string origin)
    {
        var settings = new CorsSettings { AllowedOrigins = [origin] };

        var results = settings.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(settings)).ToList();

        Assert.Single(results);
    }

    [Fact]
    public void Settings_AcceptExactOrigins() =>
        Assert.Empty(new CorsSettings { AllowedOrigins = ["https://a.example.com", "http://localhost:3000"] }
            .Validate(new System.ComponentModel.DataAnnotations.ValidationContext(new object())));
}

public sealed class NoCorsFactory : AccountsApiFactory;

public sealed class CorsWithoutOriginsTests(NoCorsFactory factory) : IClassFixture<NoCorsFactory>
{
    [Fact]
    public async Task WithoutConfiguredOrigins_NoCrossOriginCallIsAllowed()
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, AccountEndpoints.BasePath);
        request.Headers.Add("Origin", "https://app.example.com");
        request.Headers.Add("Access-Control-Request-Method", "GET");

        var response = await factory.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }
}

public sealed class RateLimitFactory : AccountsApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["RateLimiting:PermitLimit"] = "3",
        ["RateLimiting:WindowSeconds"] = "60",
    };
}

public sealed class RateLimitingTests(RateLimitFactory factory) : IClassFixture<RateLimitFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExceedingThePermitLimit_Returns429WithRetryAfterAndProblemDetails()
    {
        var client = factory.CreateClientFor("rate-owner-" + Guid.NewGuid().ToString("N"));
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(AccountEndpoints.BasePath, _ct)).StatusCode);
        }

        var limited = await client.GetAsync(AccountEndpoints.BasePath, _ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) > 0);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await limited.Content.ReadAsStringAsync(_ct));
        Assert.Equal(ErrorCatalog.TooManyRequests.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task EachCallerHasItsOwnBudget()
    {
        var busy = factory.CreateClientFor("busy-" + Guid.NewGuid().ToString("N"));
        var calm = factory.CreateClientFor("calm-" + Guid.NewGuid().ToString("N"));
        for (var i = 0; i < 4; i++)
        {
            await busy.GetAsync(AccountEndpoints.BasePath, _ct);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await busy.GetAsync(AccountEndpoints.BasePath, _ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await calm.GetAsync(AccountEndpoints.BasePath, _ct)).StatusCode);
    }

    [Fact]
    public async Task HealthChecks_AreNotRateLimited()
    {
        var client = factory.CreateClient();
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", _ct)).StatusCode);
        }
    }
}

public sealed class IdempotencyTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private const string Base = AccountEndpoints.BasePath;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AccountRequest Body(string holder = "Ana Perez") => new(holder, "ana.perez@example.com", "SAVINGS", 100m);

    private static HttpRequestMessage Post(string? key, AccountRequest body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Base) { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }

    [Fact]
    public async Task RetryWithTheSameKeyAndBody_ReplaysTheFirstResponse_WithoutCreatingAnotherAccount()
    {
        var client = factory.CreateClientFor("idem-" + Guid.NewGuid().ToString("N"));
        var key = Guid.NewGuid().ToString();
        var before = factory.Publisher.Events.Count;

        var first = await client.SendAsync(Post(key, Body()), _ct);
        var second = await client.SendAsync(Post(key, Body()), _ct);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(_ct), await second.Content.ReadAsStringAsync(_ct));
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal(1, factory.Publisher.Events.Count - before);
    }

    [Fact]
    public async Task SameKeyWithADifferentBody_IsRejectedWith422()
    {
        var client = factory.CreateClientFor("idem-" + Guid.NewGuid().ToString("N"));
        var key = Guid.NewGuid().ToString();
        await client.SendAsync(Post(key, Body()), _ct);

        var response = await client.SendAsync(Post(key, Body("Someone Else")), _ct);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_ct));
        Assert.Equal(ErrorCatalog.IdempotencyKeyReused.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheSameKeyUsedByAnotherCaller_IsIndependent()
    {
        var key = Guid.NewGuid().ToString();
        var a = factory.CreateClientFor("idem-a-" + Guid.NewGuid().ToString("N"));
        var b = factory.CreateClientFor("idem-b-" + Guid.NewGuid().ToString("N"));

        var first = await a.SendAsync(Post(key, Body()), _ct);
        var second = await b.SendAsync(Post(key, Body()), _ct);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.False(second.Headers.Contains("Idempotent-Replayed"));
    }

    [Fact]
    public async Task ARequestThatFailsValidation_ReleasesTheKey_SoTheClientCanFixAndRetry()
    {
        var client = factory.CreateClientFor("idem-" + Guid.NewGuid().ToString("N"));
        var key = Guid.NewGuid().ToString();

        var invalid = await client.SendAsync(Post(key, new AccountRequest("", "bad", "SAVINGS", 1m)), _ct);
        var fixedRequest = await client.SendAsync(Post(key, Body()), _ct);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.Created, fixedRequest.StatusCode);
    }

    [Fact]
    public async Task ARequestStillRunning_IsAnsweredWith409()
    {
        var owner = "idem-" + Guid.NewGuid().ToString("N");
        var client = factory.CreateClientFor(owner);
        var key = Guid.NewGuid().ToString();
        var body = Body();
        var hash = IdempotencyHash(body);
        await factory.Idempotency.TryReserveAsync(owner, key, hash, _ct);

        var response = await client.SendAsync(Post(key, body), _ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_ct));
        Assert.Equal(ErrorCatalog.IdempotencyRequestInProgress.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    public async Task AMalformedKey_Returns400(string key)
    {
        var client = factory.CreateOwnerClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Post(key, Body()), _ct)).StatusCode);
    }

    [Fact]
    public async Task WithoutTheHeader_EveryPostCreatesAnAccount()
    {
        var client = factory.CreateClientFor("idem-" + Guid.NewGuid().ToString("N"));

        var first = await client.SendAsync(Post(null, Body()), _ct);
        var second = await client.SendAsync(Post(null, Body()), _ct);

        Assert.NotEqual(first.Headers.Location, second.Headers.Location);
    }

    private static string IdempotencyHash(AccountRequest body) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body))));
}

public sealed class FeatureFlagFactory : AccountsApiFactory
{
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["FeatureManagement:AccountSearch"] = "false",
        ["FeatureManagement:CreditScore"] = "false",
    };
}

public sealed class FeatureFlagTests(FeatureFlagFactory factory, AccountsApiFactory defaults) : IClassFixture<FeatureFlagFactory>, IClassFixture<AccountsApiFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task DisabledFlags_MakeTheOperationsBehaveAsIfTheyDidNotExist()
    {
        var client = factory.CreateOwnerClient();
        using var search = new HttpRequestMessage(new HttpMethod("QUERY"), $"{AccountEndpoints.BasePath}/search")
        {
            Content = JsonContent.Create(new AccountSearchRequest(null, null, null)),
        };

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(search, _ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{AccountEndpoints.BasePath}/any/credit-score", _ct)).StatusCode);
    }

    [Fact]
    public async Task EnabledByDefault_TheOperationsExist()
    {
        var client = defaults.CreateOwnerClient();
        using var search = new HttpRequestMessage(new HttpMethod("QUERY"), $"{AccountEndpoints.BasePath}/search")
        {
            Content = JsonContent.Create(new AccountSearchRequest(null, null, null)),
        };

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(search, _ct)).StatusCode);
    }
}

/// <summary>Readiness reflects each dependency: replaced by controllable checks (no Docker needed).</summary>
public sealed class ReadinessFactory : AccountsApiFactory
{
    public Func<HealthStatus> Postgres { get; set; } = () => HealthStatus.Healthy;

    public Func<HealthStatus> Redis { get; set; } = () => HealthStatus.Healthy;

    public Func<HealthStatus> ServiceBus { get; set; } = () => HealthStatus.Healthy;

    protected override void ConfigureAuthentication(IServiceCollection services)
    {
        base.ConfigureAuthentication(services);
        services.Configure<HealthCheckServiceOptions>(options =>
        {
            options.Registrations.Clear();
            options.Registrations.Add(Registration("postgres", () => Postgres()));
            options.Registrations.Add(Registration("redis", () => Redis()));
            options.Registrations.Add(Registration("servicebus", () => ServiceBus()));
        });
    }

    private static HealthCheckRegistration Registration(string name, Func<HealthStatus> status) =>
        new(name, new DelegateCheck(status), failureStatus: null, tags: ["ready"]);

    private sealed class DelegateCheck(Func<HealthStatus> status) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HealthCheckResult(status()));
    }
}

public sealed class ReadinessTests(ReadinessFactory factory) : IClassFixture<ReadinessFactory>
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ready_WhenEveryDependencyIsUp()
    {
        factory.Postgres = factory.Redis = factory.ServiceBus = () => HealthStatus.Healthy;

        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health/ready", _ct)).StatusCode);
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("redis")]
    [InlineData("servicebus")]
    public async Task NotReady_WhenAnyOneDependencyIsDown(string dependency)
    {
        factory.Postgres = factory.Redis = factory.ServiceBus = () => HealthStatus.Healthy;
        switch (dependency)
        {
            case "postgres":
                factory.Postgres = () => HealthStatus.Unhealthy;
                break;
            case "redis":
                factory.Redis = () => HealthStatus.Unhealthy;
                break;
            default:
                factory.ServiceBus = () => HealthStatus.Unhealthy;
                break;
        }

        var response = await factory.CreateClient().GetAsync("/health/ready", _ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Live_StaysUp_EvenWhenDependenciesAreDown()
    {
        factory.Postgres = factory.Redis = factory.ServiceBus = () => HealthStatus.Unhealthy;

        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health/live", _ct)).StatusCode);
    }

    [Fact]
    public void TheRealApplication_RegistersAReadinessCheckPerAdapter()
    {
        using var real = new AccountsApiFactory();
        var registrations = real.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        Assert.Contains(registrations, r => r.Name == "postgres" && r.Tags.Contains("ready"));
        Assert.Contains(registrations, r => r.Name == "redis" && r.Tags.Contains("ready"));
        Assert.Contains(registrations, r => r.Name == "servicebus" && r.Tags.Contains("ready"));
        Assert.NotNull(Substitute.For<IHealthCheck>());
    }
}
