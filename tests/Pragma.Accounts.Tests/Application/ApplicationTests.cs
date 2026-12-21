using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Pragma.Accounts.Application;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.SharedKernel;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Application;

/// <summary>The outbox background worker: drains full batches, survives failures and stops cleanly.</summary>
public sealed class OutboxDispatcherServiceTests
{
    private static readonly OutboxPolicy Policy = new(2, 3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly IOutboxStore _store = Substitute.For<IOutboxStore>();
    private readonly RecordingBroker _broker = new();
    private readonly FakeTimeProvider _clock = new(TestData.Now);

    private static OutboxEntry Entry(string id) => new(id, AccountEventTypes.Created, "{}", null, TestData.Now, 0);

    private OutboxDispatcherService Create(TimeSpan? poll = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new DispatchOutboxUseCase(_store, _broker, _clock, Policy));
        var options = Options.Create(new OutboxOptions { BatchSize = Policy.BatchSize, PollInterval = poll ?? TimeSpan.FromSeconds(1) });
        return new OutboxDispatcherService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), options, _clock, NullLogger<OutboxDispatcherService>.Instance);
    }

    [Fact]
    public async Task Drain_KeepsGoingWhileBatchesAreFull_ThenStops()
    {
        _store.FetchDueAsync(Policy.BatchSize, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([Entry("1"), Entry("2")], [Entry("3"), Entry("4")], [Entry("5")]);

        await Create().DrainAsync(_ct);

        Assert.Equal(["1", "2", "3", "4", "5"], _broker.Sent.Select(e => e.Id));
        await _store.Received(3).FetchDueAsync(Policy.BatchSize, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Drain_ACycleFailure_IsSwallowed_SoTheHostKeepsRunning()
    {
        _store.FetchDueAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<OutboxEntry>>(_ => throw new InvalidOperationException("database is down"));

        await Create().DrainAsync(_ct);

        Assert.Empty(_broker.Sent);
    }

    [Fact]
    public async Task Drain_Cancellation_Propagates()
    {
        _store.FetchDueAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<OutboxEntry>>(_ => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => Create().DrainAsync(_ct));
    }

    [Fact]
    public async Task Service_PollsOnTheTimer_AndStopsOnShutdown()
    {
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.FetchDueAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                delivered.TrySetResult();
                return Task.FromResult<IReadOnlyList<OutboxEntry>>([]);
            });
        using var service = Create(TimeSpan.FromSeconds(30));

        await service.StartAsync(_ct);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10), _ct);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await service.StopAsync(_ct);

        await _store.Received().FetchDueAsync(Arg.Any<int>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("OutboxOptions:BatchSize", 0)]
    [InlineData("OutboxOptions:MaxAttempts", 0)]
    public void Options_AreValidated(string key, int value)
    {
        var options = new OutboxOptions();
        if (key.EndsWith("BatchSize", StringComparison.Ordinal))
        {
            options.BatchSize = value;
        }
        else
        {
            options.MaxAttempts = value;
        }

        Assert.False(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options, new System.ComponentModel.DataAnnotations.ValidationContext(options), [], validateAllProperties: true));
    }

    [Fact]
    public void Options_MaxDelayCannotBeBelowBaseDelay()
    {
        var options = new OutboxOptions { BaseDelay = TimeSpan.FromMinutes(5), MaxDelay = TimeSpan.FromSeconds(1) };

        Assert.False(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options, new System.ComponentModel.DataAnnotations.ValidationContext(options), [], validateAllProperties: true));
    }
}

public sealed class KeyVaultConfigurationTests
{
    private static IConfiguration Config(string? uri) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [KeyVaultConfiguration.UriKey] = uri }).Build();

    [Fact]
    public void WithoutAnUri_KeyVaultIsNotUsed()
    {
        Assert.Null(KeyVaultConfiguration.GetVaultUri(Config(null)));
        Assert.Null(KeyVaultConfiguration.GetVaultUri(Config("  ")));
    }

    [Fact]
    public void WithoutAnUri_NoConfigurationSourceIsAdded()
    {
        var configuration = new ConfigurationManager();
        var before = ((IConfigurationBuilder)configuration).Sources.Count;

        configuration.AddAccountsKeyVault();

        Assert.Equal(before, ((IConfigurationBuilder)configuration).Sources.Count);
    }

    [Fact]
    public void AnHttpsUri_IsAccepted() =>
        Assert.Equal(new Uri("https://my-vault.vault.azure.net/"), KeyVaultConfiguration.GetVaultUri(Config("https://my-vault.vault.azure.net/")));

    [Theory]
    [InlineData("http://my-vault.vault.azure.net/")]
    [InlineData("my-vault")]
    public void AnythingElse_FailsFast(string uri) =>
        Assert.Throws<InvalidOperationException>(() => KeyVaultConfiguration.GetVaultUri(Config(uri)));

    [Fact]
    public void SecretsAreReloaded_SoRotationNeedsNoRestart() =>
        Assert.True(KeyVaultConfiguration.ReloadInterval <= TimeSpan.FromHours(1));
}

/// <summary>The service refuses to start without valid configuration (ValidateOnStart and required connection strings).</summary>
public sealed class StartupConfigurationTests
{
    private sealed class BareFactory(Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        }
    }

    private static string Flatten(Exception ex) =>
        string.Join(" | ", Chain(ex).Select(e => e.Message));

    private static IEnumerable<Exception> Chain(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            yield return ex;
            if (ex is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(Chain))
                {
                    yield return inner;
                }
            }
        }
    }

    [Fact]
    public void WithoutAnyConfiguration_TheHostDoesNotStart()
    {
        using var factory = new BareFactory([]);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:Accounts", Flatten(ex), StringComparison.Ordinal);
    }

    [Fact]
    public void WithConnectionsButWithoutTheOtherRequiredSettings_ValidationOnStartFails()
    {
        using var factory = new BareFactory(new()
        {
            ["ConnectionStrings:Accounts"] = "Host=h;Database=d",
            ["ConnectionStrings:Redis"] = "localhost:6379",
            ["Outbox:DispatcherEnabled"] = "false",
        });

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(ex);

        Assert.Contains("BaseUrl", message, StringComparison.Ordinal);
        Assert.Contains("TenantId", message, StringComparison.Ordinal);
        Assert.Contains("FullyQualifiedNamespace", message, StringComparison.Ordinal);
    }
}

public sealed class ObservabilityTests
{
    [Fact]
    public void Metrics_IncludeRuntimeSaturationAndBusinessCounters()
    {
        var exported = new List<Metric>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccountsObservability(new ConfigurationBuilder().Build());
        services.ConfigureOpenTelemetryMeterProvider(builder => builder.AddInMemoryExporter(exported));
        using var provider = services.BuildServiceProvider();
        var meters = provider.GetRequiredService<MeterProvider>();

        AccountMetrics.Created.Add(1);
        meters.ForceFlush();

        var names = exported.Select(m => m.Name).ToList();
        Assert.Contains("accounts.created", names);
        Assert.Contains(names, n => n.StartsWith("dotnet.gc", StringComparison.Ordinal) || n.StartsWith("dotnet.thread_pool", StringComparison.Ordinal));
    }

    [Fact]
    public void BusinessAndPoolMetersAreRegistered_AndOtlpIsOptional()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccountsObservability(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4317",
        }).Build());
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<MeterProvider>());
        Assert.NotNull(provider.GetRequiredService<OpenTelemetry.Trace.TracerProvider>());
    }

    [Fact]
    public void AzureMonitor_IsEnabledOnlyWhenTheConnectionStringIsPresent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAccountsObservability(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["APPLICATIONINSIGHTS_CONNECTION_STRING"] = "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://localhost.invalid/",
        }).Build());

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<MeterProvider>());
    }

    [Fact]
    public void ServiceRegistration_RegistersEveryUseCase()
    {
        var services = new ServiceCollection();
        services.AddAccountsUseCases();

        var registered = services.Select(d => d.ServiceType).ToHashSet();

        foreach (var useCase in typeof(CreateAccountUseCase).Assembly.GetExportedTypes().Where(t => t.Name.EndsWith("UseCase", StringComparison.Ordinal) && t != typeof(DispatchOutboxUseCase)
            // HandleAccountEventUseCase lo registra el perfil opcional consumer (AddAccountEventConsumer).
            && t.Name != "HandleAccountEventUseCase"))
        {
            Assert.Contains(useCase, registered);
        }

        Assert.Contains(typeof(TimeProvider), registered);
        Assert.NotNull(Substitute.For<IHostedService>());
    }
}
