using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.FeatureManagement;
using Microsoft.OpenApi;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>Rate limiting settings (section "RateLimiting").</summary>
public sealed class RateLimitSettings
{
    public const string Section = "RateLimiting";
    public const string PolicyName = "api";

    /// <summary>Requests allowed per window and per caller (object id, or IP address when anonymous).</summary>
    [Range(1, 100000)]
    public int PermitLimit { get; set; } = 100;

    /// <summary>Window length in seconds.</summary>
    [Range(1, 3600)]
    public int WindowSeconds { get; set; } = 60;
}

/// <summary>Documentation endpoints (section "OpenApi"). Disabled by default; enable per environment.</summary>
public sealed class OpenApiSettings
{
    public const string Section = "OpenApi";

    public bool Enabled { get; set; }
}

/// <summary>Names of the feature flags (section "FeatureManagement").</summary>
public static class FeatureNames
{
    public const string AccountSearch = "AccountSearch";
    public const string CreditScore = "CreditScore";
}

public static class ApiServiceCollectionExtensions
{
    /// <summary>Limit of the body size to avoid memory abuse.</summary>
    public const long MaxRequestBodyBytes = 64 * 1024;

    public const string OpenApiDocumentPath = "/openapi/v1.json";

    /// <summary>
    /// Registers the HTTP surface: ProblemDetails (RFC 7807) and exception handler, sensitive-data JSON
    /// masking, Entra ID authentication and authorization, CORS, rate limiting, OpenAPI and feature flags.
    /// </summary>
    public static IServiceCollection AddAccountsApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddProblemDetails(options => options.CustomizeProblemDetails = ctx =>
            ctx.ProblemDetails.Extensions.TryAdd("traceId", ctx.HttpContext.TraceIdentifier));

        // Binding errors (malformed JSON, body too large) go through the same handler.
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolver = SensitiveJson.CreateResolver());

        services.AddAccountsSecurity(configuration);
        services.AddAccountsCors(configuration);
        services.AddAccountsRateLimiting();
        services.AddAccountsOpenApi(configuration);
        services.AddFeatureManagement(configuration.GetSection("FeatureManagement"));
        return services;
    }

    /// <summary>
    /// Pipeline: error handling, Swagger UI (when enabled), CORS, authentication, rate limiting, authorization.
    /// Call before mapping the endpoints.
    /// </summary>
    public static WebApplication UseAccountsApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (app.Services.GetRequiredService<IOptions<OpenApiSettings>>().Value.Enabled)
        {
            app.UseSwaggerUI(ui =>
            {
                ui.SwaggerEndpoint(OpenApiDocumentPath, "Pragma Accounts v1");
                ui.RoutePrefix = "swagger";
            });
        }

        app.UseCors(CorsSettings.PolicyName);
        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseAuthorization();
        return app;
    }

    private static void AddAccountsRateLimiting(this IServiceCollection services)
    {
        services.AddOptions<RateLimitSettings>()
            .BindConfiguration(RateLimitSettings.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<RateLimitSettings>>((limiter, settings) =>
        {
            var permits = settings.Value;
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(RateLimitSettings.PolicyName, http => RateLimitPartition.GetFixedWindowLimiter(
                PartitionKey(http),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = permits.PermitLimit,
                    Window = TimeSpan.FromSeconds(permits.WindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));
            limiter.OnRejected = WriteRejectionAsync;
        });
    }

    private static string PartitionKey(HttpContext http) =>
        http.User.FindFirst("oid")?.Value
        ?? http.User.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
        ?? http.Connection.RemoteIpAddress?.ToString()
        ?? "anonymous";

    private static async ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var http = context.HttpContext;
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            http.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = ErrorCatalog.TooManyRequests.DefaultMessage,
            Instance = http.Request.Path,
        };
        problem.Extensions["code"] = ErrorCatalog.TooManyRequests.Code;
        await http.RequestServices.GetRequiredService<IProblemDetailsService>()
            .TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem })
            .ConfigureAwait(false);
    }

    private static void AddAccountsOpenApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OpenApiSettings>().Bind(configuration.GetSection(OpenApiSettings.Section));
        services.AddOpenApi("v1", options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info = new OpenApiInfo
                {
                    Title = "Pragma Accounts API",
                    Version = "v1",
                    Description = "Accounts service. Authenticated with Microsoft Entra ID (OAuth 2.0 bearer tokens).",
                };
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["Bearer"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        BearerFormat = "JWT",
                        Description = "Microsoft Entra ID access token for this API.",
                    },
                };
                document.Security =
                [
                    new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", document)] = [] },
                ];
                return Task.CompletedTask;
            });
        });
    }
}

/// <summary>Returns 404 when a feature flag is off, so a disabled operation behaves as if it did not exist.</summary>
internal sealed class FeatureGateFilter(string feature) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var features = context.HttpContext.RequestServices.GetRequiredService<IFeatureManager>();
        return await features.IsEnabledAsync(feature).ConfigureAwait(false)
            ? await next(context).ConfigureAwait(false)
            : TypedResults.NotFound();
    }
}

internal static class ETags
{
    public static string Format(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    /// <summary>
    /// Reads If-Match. A missing header on a write is a 428; a header that cannot match is a 412.
    /// </summary>
    public static long? ParseIfMatch(HttpRequest request, bool required)
    {
        var header = request.Headers.IfMatch.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return required ? throw new BusinessException(ErrorCatalog.PreconditionRequired) : null;
        }

        var tag = header.Trim();
        if (tag.StartsWith("W/", StringComparison.Ordinal))
        {
            tag = tag[2..];
        }

        return tag.Length > 2 && tag[0] == '"' && tag[^1] == '"'
            && long.TryParse(tag[1..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : throw new ConcurrencyException("If-Match is not an entity tag issued by this API");
    }
}
