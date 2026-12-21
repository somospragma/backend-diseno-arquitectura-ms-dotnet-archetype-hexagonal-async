using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.CreditScore;

/// <summary>Settings of the credit score client (section "CreditScore"). Validated at startup, no default host.</summary>
public sealed class CreditScoreOptions
{
    public const string Section = "CreditScore";

    /// <summary>Base URL of the provider. Required: there is intentionally no default.</summary>
    [Required]
    [Url]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Time limit of a single HTTP attempt.</summary>
    [Range(typeof(TimeSpan), "00:00:00.100", "00:01:00")]
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Time limit of the whole call including retries.</summary>
    [Range(typeof(TimeSpan), "00:00:00.500", "00:05:00")]
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Bulkhead: maximum concurrent calls to the provider; further calls wait in the queue or are rejected.</summary>
    [Range(1, 1000)]
    public int MaxConcurrentRequests { get; set; } = 50;

    /// <summary>Bulkhead queue: calls allowed to wait for a free slot before being rejected.</summary>
    [Range(0, 1000)]
    public int QueueLimit { get; set; } = 10;
}

/// <summary>DTO of the external provider: the external contract does not leak into the domain.</summary>
internal sealed record CreditScoreDto(string? AccountId, int Score, string? Rating);

/// <summary>HTTP client of the credit score provider.</summary>
internal sealed class HttpCreditScoreGateway(HttpClient http) : ICreditScoreGateway
{
    public async Task<Domain.Model.Accounts.CreditScore> GetAsync(string accountId, CancellationToken cancellationToken)
    {
        try
        {
            var dto = await http.GetFromJsonAsync<CreditScoreDto>(
                    $"/api/v1/credit-scores/{Uri.EscapeDataString(accountId)}", cancellationToken)
                .ConfigureAwait(false);
            return dto is null
                ? throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Empty response from credit score provider")
                : new Domain.Model.Accounts.CreditScore(accountId, dto.Score, dto.Rating ?? "UNKNOWN");
        }
        catch (HttpRequestException ex)
        {
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, innerException: ex);
        }
        catch (ExecutionRejectedException ex)
        {
            // Bulkhead full, circuit open or total timeout: fail fast instead of piling up callers.
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Credit score provider rejected the call", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Client timeout (not a cancellation by the caller).
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Credit score provider timed out", ex);
        }
    }
}

public static class CreditScoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the HTTP client with the standard resilience pipeline: bulkhead (concurrency limiter),
    /// total timeout, retry, circuit breaker and per-attempt timeout. Returns the builder so the
    /// composition root can append handlers (for example correlation id propagation).
    /// </summary>
    public static IHttpClientBuilder AddHttpCreditScoreGateway(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<CreditScoreOptions>()
            .Bind(configuration.GetSection(CreditScoreOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        var settings = configuration.GetSection(CreditScoreOptions.Section).Get<CreditScoreOptions>() ?? new CreditScoreOptions();

        var builder = services.AddHttpClient<ICreditScoreGateway, HttpCreditScoreGateway>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<CreditScoreOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            client.Timeout = options.TotalTimeout + TimeSpan.FromSeconds(5);
        });
        builder.AddStandardResilienceHandler(resilience =>
        {
            resilience.AttemptTimeout.Timeout = settings.Timeout;
            resilience.TotalRequestTimeout.Timeout = settings.TotalTimeout;
            var sampling = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, settings.Timeout.Ticks * 2));
            resilience.CircuitBreaker.SamplingDuration = sampling;
            resilience.RateLimiter.DefaultRateLimiterOptions.PermitLimit = settings.MaxConcurrentRequests;
            resilience.RateLimiter.DefaultRateLimiterOptions.QueueLimit = settings.QueueLimit;
        });
        return builder;
    }
}
