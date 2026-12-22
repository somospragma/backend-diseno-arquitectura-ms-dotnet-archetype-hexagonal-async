using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Infrastructure.Cache;
using Pragma.Accounts.Infrastructure.CreditScore;
using Pragma.Accounts.Infrastructure.Messaging;

namespace Pragma.Accounts.Tests.Infrastructure;

public sealed class DistributedAccountCacheTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static DistributedAccountCache Create(IDistributedCache cache) =>
        new(cache, Options.Create(new CacheOptions()), NullLogger<DistributedAccountCache>.Instance);

    [Fact]
    public async Task SetThenGet_RoundTripsEveryField_AndEvictRemoves()
    {
        var cache = Create(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var account = TestData.Stored(version: 4);

        await cache.SetAsync(account, _ct);
        var hit = await cache.GetAsync("acc-1", _ct);
        await cache.EvictAsync("acc-1", _ct);

        Assert.NotNull(hit);
        Assert.Equal(account.Value.Email.Value, hit.Value.Email.Value);
        Assert.Equal(account.Value.OwnerId, hit.Value.OwnerId);
        Assert.Equal(TestData.Rev(4), hit.Revision);
        Assert.Equal(account.Value.Status, hit.Value.Status);
        Assert.Equal(account.Value.Balance, hit.Value.Balance);
        Assert.Null(await cache.GetAsync("acc-1", _ct));
    }

    [Fact]
    public async Task AnEntryWithoutRevision_IsAMiss()
    {
        var store = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var older = """
            {"id":"acc-1","holderName":"Ana Perez","email":"ana.perez@example.com","accountType":"SAVINGS","balance":100,
             "status":"ACTIVE","createdAt":"2026-01-15T10:00:00+00:00","ownerId":"owner-0001","version":4}
            """;
        await store.SetAsync(DistributedAccountCache.Key("acc-1"), System.Text.Encoding.UTF8.GetBytes(older), new DistributedCacheEntryOptions(), _ct);

        Assert.Null(await Create(store).GetAsync("acc-1", _ct));
    }

    [Fact]
    public async Task Failures_AreSwallowed()
    {
        var broken = Substitute.For<IDistributedCache>();
        broken.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("down"));
        broken.SetAsync(Arg.Any<string>(), Arg.Any<byte[]>(), Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("down"));
        broken.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("down"));
        var cache = Create(broken);

        Assert.Null(await cache.GetAsync("acc-1", _ct));
        await cache.SetAsync(TestData.Stored(), _ct);
        await cache.EvictAsync("acc-1", _ct);
    }

    [Fact]
    public void Key_IsNamespaced() => Assert.Equal("accounts:acc-1", DistributedAccountCache.Key("acc-1"));

    [Fact]
    public async Task HealthCheck_ReflectsTheCacheAvailability()
    {
        var healthy = new RedisHealthCheck(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var broken = Substitute.For<IDistributedCache>();
        broken.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("down"));

        Assert.Equal(HealthStatus.Healthy, (await healthy.CheckHealthAsync(new HealthCheckContext(), _ct)).Status);
        Assert.Equal(HealthStatus.Unhealthy, (await new RedisHealthCheck(broken).CheckHealthAsync(new HealthCheckContext(), _ct)).Status);
    }

    [Fact]
    public void Registration_ValidatesOptions_AndRequiresTheConnectionString()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRedisAccountCache(new ConfigurationBuilder().Build()));
        var services = new ServiceCollection();
        services.AddRedisAccountCache(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Redis"] = "localhost:6379",
            ["Cache:SyncTimeoutMs"] = "5",
        }).Build());
        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<CacheOptions>>().Value);
    }

    [Fact]
    public void Registration_AppliesExplicitRedisTimeouts()
    {
        var services = new ServiceCollection();
        services.AddRedisAccountCache(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Redis"] = "localhost:6379",
            ["Cache:ConnectTimeoutMs"] = "1500",
            ["Cache:SyncTimeoutMs"] = "700",
            ["Cache:AsyncTimeoutMs"] = "800",
        }).Build());
        using var provider = services.BuildServiceProvider();

        var redis = provider.GetRequiredService<IOptions<Microsoft.Extensions.Caching.StackExchangeRedis.RedisCacheOptions>>().Value.ConfigurationOptions!;

        Assert.Equal(1500, redis.ConnectTimeout);
        Assert.Equal(700, redis.SyncTimeout);
        Assert.Equal(800, redis.AsyncTimeout);
        Assert.False(redis.AbortOnConnectFail);
    }
}

public sealed class ServiceBusEventBrokerTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly ServiceBusSender _sender = Substitute.For<ServiceBusSender>();

    private static OutboxEntry Entry(string? correlationId = "corr-1") =>
        new("evt-1", AccountEventTypes.Created, """{"accountId":"acc-1","schemaVersion":"1.0"}""", correlationId, TestData.Now, 0);

    [Fact]
    public async Task Send_UsesTheEventIdAsMessageIdForDeduplication_AndCarriesContractMetadata()
    {
        ServiceBusMessage? sent = null;
        await _sender.SendMessageAsync(Arg.Do<ServiceBusMessage>(m => sent = m), Arg.Any<CancellationToken>());

        await new ServiceBusEventBroker(_sender).SendAsync(Entry(), _ct);

        Assert.NotNull(sent);
        Assert.Equal("evt-1", sent.MessageId);
        Assert.Equal("application/json", sent.ContentType);
        Assert.Equal(AccountEventTypes.Created, sent.Subject);
        Assert.Equal("corr-1", sent.CorrelationId);
        Assert.Equal("1.0", sent.ApplicationProperties["schemaVersion"]);
        Assert.Equal(AccountEventTypes.Created, sent.ApplicationProperties["eventType"]);
        Assert.Equal("corr-1", sent.ApplicationProperties["correlationId"]);
        Assert.Contains("\"accountId\":\"acc-1\"", sent.Body.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_WithoutCorrelationId_OmitsTheProperty()
    {
        ServiceBusMessage? sent = null;
        await _sender.SendMessageAsync(Arg.Do<ServiceBusMessage>(m => sent = m), Arg.Any<CancellationToken>());

        await new ServiceBusEventBroker(_sender).SendAsync(Entry(correlationId: null), _ct);

        Assert.False(sent!.ApplicationProperties.ContainsKey("correlationId"));
    }

    [Fact]
    public async Task Send_ServiceBusFailure_BecomesTechnicalException()
    {
        _sender.SendMessageAsync(Arg.Any<ServiceBusMessage>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy));

        var ex = await Assert.ThrowsAsync<TechnicalException>(() => new ServiceBusEventBroker(_sender).SendAsync(Entry(), _ct));

        Assert.Equal(ErrorCatalog.EventPublisherUnavailable, ex.Error);
    }

    [Fact]
    public async Task HealthCheck_ReportsUnhealthyWhenTheLinkCannotBeOpened()
    {
        _sender.CreateMessageBatchAsync(Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(ServiceBusModelFactory.ServiceBusMessageBatch(1024, [])));

        Assert.Equal(HealthStatus.Healthy, (await new ServiceBusHealthCheck(_sender).CheckHealthAsync(new HealthCheckContext(), _ct)).Status);

        var broken = Substitute.For<ServiceBusSender>();
        broken.CreateMessageBatchAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask<ServiceBusMessageBatch>>(_ => throw new ServiceBusException("down", ServiceBusFailureReason.ServiceCommunicationProblem));
        Assert.Equal(HealthStatus.Unhealthy, (await new ServiceBusHealthCheck(broken).CheckHealthAsync(new HealthCheckContext(), _ct)).Status);
    }

    [Fact]
    public void Options_RequireExactlyOneAuthenticationMode()
    {
        static bool Valid(ServiceBusOptions o) =>
            Validator.TryValidateObject(o, new ValidationContext(o), [], validateAllProperties: true);

        Assert.False(Valid(new ServiceBusOptions { QueueName = "q" }));
        Assert.False(Valid(new ServiceBusOptions { QueueName = "q", FullyQualifiedNamespace = "ns.servicebus.windows.net", ConnectionString = "Endpoint=sb://x/" }));
        Assert.True(Valid(new ServiceBusOptions { QueueName = "q", FullyQualifiedNamespace = "ns.servicebus.windows.net" }));
        Assert.True(Valid(new ServiceBusOptions { QueueName = "q", ConnectionString = "Endpoint=sb://x/" }));
        Assert.False(Valid(new ServiceBusOptions { FullyQualifiedNamespace = "ns.servicebus.windows.net" }));
    }

    [Fact]
    public async Task Client_IsCreatedForBothAuthenticationModes_WithConfiguredRetries()
    {
        await using var byConnection = MessagingServiceCollectionExtensions.CreateClient(
            new ServiceBusOptions { QueueName = "q", ConnectionString = "Endpoint=sb://localhost/;SharedAccessKeyName=n;SharedAccessKey=" + Convert.ToBase64String("k"u8), MaxRetries = 5 });
        await using var byIdentity = MessagingServiceCollectionExtensions.CreateClient(
            new ServiceBusOptions { QueueName = "q", FullyQualifiedNamespace = "ns.servicebus.windows.net" });

        Assert.Equal("localhost", byConnection.FullyQualifiedNamespace);
        Assert.Equal("ns.servicebus.windows.net", byIdentity.FullyQualifiedNamespace);
    }

    [Fact]
    public async Task Registration_ExposesTheBrokerAndAReadinessCheck()
    {
        var services = new ServiceCollection();
        services.AddServiceBusEventBroker(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Messaging:ServiceBus:ConnectionString"] = "Endpoint=sb://localhost/;SharedAccessKeyName=n;SharedAccessKey=" + Convert.ToBase64String("k"u8),
            ["Messaging:ServiceBus:QueueName"] = "account-events",
        }).Build());
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<ServiceBusEventBroker>(provider.GetRequiredService<IEventBroker>());
        var registrations = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;
        Assert.Contains(registrations, r => r.Name == "servicebus" && r.Tags.Contains("ready"));
    }
}

public sealed class HttpCreditScoreGatewayTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static HttpCreditScoreGateway Create(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new HttpClient(new StubHandler(responder)) { BaseAddress = new Uri("http://provider") });

    [Fact]
    public async Task Get_MapsProviderResponse()
    {
        var gateway = Create(request =>
        {
            Assert.Equal("/api/v1/credit-scores/acc%201", request.RequestUri!.AbsolutePath);
            return Json("""{"accountId":"acc 1","score":710,"rating":"A"}""");
        });

        var score = await gateway.GetAsync("acc 1", _ct);

        Assert.Equal(new CreditScore("acc 1", 710, "A"), score);
    }

    [Fact]
    public async Task Get_MissingRating_DefaultsToUnknown() =>
        Assert.Equal("UNKNOWN", (await Create(_ => Json("""{"score":500}""")).GetAsync("acc-1", _ct)).Rating);

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Get_ProviderError_ThrowsTechnical(HttpStatusCode status)
    {
        var ex = await Assert.ThrowsAsync<TechnicalException>(() => Create(_ => new HttpResponseMessage(status)).GetAsync("acc-1", _ct));

        Assert.Equal(ErrorCatalog.CreditScoreUnavailable, ex.Error);
    }

    [Fact]
    public async Task Get_NullBody_ThrowsTechnical() =>
        await Assert.ThrowsAsync<TechnicalException>(() => Create(_ => Json("null")).GetAsync("acc-1", _ct));

    [Fact]
    public async Task Get_Timeout_ThrowsTechnical() =>
        await Assert.ThrowsAsync<TechnicalException>(() => Create(_ => throw new TaskCanceledException("timeout")).GetAsync("acc-1", _ct));

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}

/// <summary>Resilience of the credit score client: timeouts, bulkhead and the rejection mapping.</summary>
public sealed class CreditScoreResilienceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static ServiceProvider Build(Dictionary<string, string?> settings, HttpMessageHandler primary)
    {
        settings["CreditScore:BaseUrl"] = "https://provider.test";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpCreditScoreGateway(new ConfigurationBuilder().AddInMemoryCollection(settings).Build())
            .ConfigurePrimaryHttpMessageHandler(() => primary);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Options_RequireABaseUrl_AndRejectInvalidTimeouts()
    {
        var services = new ServiceCollection();
        services.AddHttpCreditScoreGateway(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CreditScore:Timeout"] = "00:00:00",
        }).Build());
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<CreditScoreOptions>>().Value);
        Assert.Contains("BaseUrl", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Timeout", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TimeoutsAndBulkhead_AreAppliedToThePipeline()
    {
        using var provider = Build(
            new()
            {
                ["CreditScore:Timeout"] = "00:00:01",
                ["CreditScore:TotalTimeout"] = "00:00:07",
                ["CreditScore:MaxConcurrentRequests"] = "3",
                ["CreditScore:QueueLimit"] = "1",
            },
            new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var resilience = provider.GetRequiredService<IOptionsMonitor<HttpStandardResilienceOptions>>().Get("ICreditScoreGateway-standard");

        Assert.Equal(TimeSpan.FromSeconds(1), resilience.AttemptTimeout.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(7), resilience.TotalRequestTimeout.Timeout);
        Assert.Equal(3, resilience.RateLimiter.DefaultRateLimiterOptions.PermitLimit);
        Assert.Equal(1, resilience.RateLimiter.DefaultRateLimiterOptions.QueueLimit);
    }

    /// <summary>Bulkhead: with two permits and no queue, the third concurrent call is rejected immediately instead of piling up.</summary>
    [Fact]
    public async Task Bulkhead_RejectsCallsBeyondTheConcurrencyLimit_AsTechnicalExceptions()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var primary = new FakeHandler(async _ =>
        {
            Interlocked.Increment(ref started);
            await release.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"score":700,"rating":"A"}""", Encoding.UTF8, "application/json"),
            };
        });
        using var provider = Build(
            new() { ["CreditScore:MaxConcurrentRequests"] = "2", ["CreditScore:QueueLimit"] = "0", ["CreditScore:TotalTimeout"] = "00:00:30", ["CreditScore:Timeout"] = "00:00:30" },
            primary);
        var gateway = provider.GetRequiredService<ICreditScoreGateway>();

        var first = gateway.GetAsync("a", _ct);
        var second = gateway.GetAsync("b", _ct);
        while (Volatile.Read(ref started) < 2)
        {
            await Task.Delay(10, _ct);
        }

        var rejected = await Assert.ThrowsAsync<TechnicalException>(() => gateway.GetAsync("c", _ct));
        release.SetResult();

        Assert.Equal(ErrorCatalog.CreditScoreUnavailable, rejected.Error);
        Assert.Equal(700, (await first).Score);
        Assert.Equal(700, (await second).Score);
        Assert.Equal(2, Volatile.Read(ref started));
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
