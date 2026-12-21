using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Tests.TestSupport;

namespace Pragma.Accounts.Tests.Api;

/// <summary>
/// Starts the real application with the driven adapters replaced by in-memory doubles and the Entra ID
/// JWT scheme replaced by <see cref="TestAuthHandler"/>.
/// </summary>
public class AccountsApiFactory : WebApplicationFactory<Program>
{
    public InMemoryAccountRepository Accounts { get; } = new();

    public RecordingPublisher Publisher { get; } = new();

    public InMemoryIdempotencyStore Idempotency { get; } = new();

    public ICreditScoreGateway CreditScores { get; } = Substitute.For<ICreditScoreGateway>();

    /// <summary>Extra configuration for derived factories (rate limit, CORS, feature flags...).</summary>
    protected virtual IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>();

    public HttpClient CreateClientFor(string oid, params string[] roles)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.OidHeader, oid);
        if (roles.Length > 0)
        {
            client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, string.Join(',', roles));
        }

        return client;
    }

    public HttpClient CreateOwnerClient() => CreateClientFor(TestData.OwnerId);

    public HttpClient CreateAdminClient() => CreateClientFor(TestData.AdminId, "Accounts.Admin");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Accounts"] = "Host=localhost;Database=accounts_test",
            ["ConnectionStrings:Redis"] = "localhost:6379",
            ["Messaging:ServiceBus:ConnectionString"] = "Endpoint=sb://localhost/;SharedAccessKeyName=test;SharedAccessKey=" + Convert.ToBase64String("test-key"u8),
            ["Outbox:DispatcherEnabled"] = "false",
            ["CreditScore:BaseUrl"] = "https://credit-score.test",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000001",
            ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000002",
            ["OpenApi:Enabled"] = "true",
            ["RateLimiting:PermitLimit"] = "100000",
        };
        foreach (var (key, value) in ExtraSettings)
        {
            settings[key] = value;
        }

        foreach (var (key, value) in settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAccountRepository>();
            services.RemoveAll<ICacheGateway>();
            services.RemoveAll<IEventPublisher>();
            services.RemoveAll<IUnitOfWork>();
            services.RemoveAll<IIdempotencyStore>();
            services.RemoveAll<ICreditScoreGateway>();
            services.AddSingleton<IAccountRepository>(Accounts);
            services.AddSingleton<ICacheGateway, NoCache>();
            services.AddSingleton<IEventPublisher>(Publisher);
            services.AddSingleton<IUnitOfWork, PassthroughUnitOfWork>();
            services.AddSingleton<IIdempotencyStore>(Idempotency);
            services.AddSingleton(CreditScores);

            ConfigureAuthentication(services);
        });
    }

    /// <summary>By default the Entra ID JWT scheme is replaced by a header-driven test handler.</summary>
    protected virtual void ConfigureAuthentication(IServiceCollection services) =>
        services.AddAuthentication(options =>
            {
                options.DefaultScheme = TestAuthHandler.SchemeName;
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
}
