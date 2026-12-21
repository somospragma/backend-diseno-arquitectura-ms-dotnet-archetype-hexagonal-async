using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>
/// Propagates X-Correlation-Id: takes it from the request when valid or generates one, adds it to the
/// log scope and to the Activity baggage (so the outbox and outgoing calls can carry it) and echoes it
/// in the response.
/// </summary>
public sealed partial class CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
{
    public const string HeaderName = "X-Correlation-Id";
    public const string ItemKey = "CorrelationId";
    public const string BaggageKey = "correlationId";

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var incoming = context.Request.Headers[HeaderName].ToString();

        // Only a bounded format is accepted: prevents log and header injection. The regex already rules out
        // line breaks; removing them explicitly also makes the sanitization visible to static analysis (CodeQL cs/log-forging).
        var correlationId = SafeId().IsMatch(incoming)
            ? incoming.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal)
            : Guid.NewGuid().ToString();
        context.Items[ItemKey] = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        // Baggage needs an Activity; create a local one when no tracing listener created it.
        var ownActivity = Activity.Current is null ? new Activity("pragma.request").Start() : null;
        try
        {
            Activity.Current?.SetBaggage(BaggageKey, correlationId);
            using (logger.BeginScope(new Dictionary<string, object> { [BaggageKey] = correlationId }))
            {
                await next(context).ConfigureAwait(false);
            }
        }
        finally
        {
            ownActivity?.Stop();
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")]
    private static partial Regex SafeId();
}

/// <summary>Copies the current correlation id to outgoing HTTP calls (AddHttpMessageHandler).</summary>
public sealed class CorrelationIdDelegatingHandler(IHttpContextAccessor accessor) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var correlationId = accessor.HttpContext?.Items[CorrelationIdMiddleware.ItemKey] as string
            ?? Activity.Current?.GetBaggageItem(CorrelationIdMiddleware.BaggageKey);
        if (correlationId is not null && !request.Headers.Contains(CorrelationIdMiddleware.HeaderName))
        {
            request.Headers.Add(CorrelationIdMiddleware.HeaderName, correlationId);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Security headers for APIs (OWASP Secure Headers Project), including HSTS.</summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    public const string StrictTransportSecurity = "max-age=31536000; includeSubDomains";

    private const string ApiContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";

    // Swagger UI needs inline scripts and styles. It is only reachable when OpenApi:Enabled is true (off in production).
    private const string SwaggerContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var isSwagger = context.Request.Path.StartsWithSegments("/swagger", StringComparison.OrdinalIgnoreCase);
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["Strict-Transport-Security"] = StrictTransportSecurity;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["X-Frame-Options"] = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Content-Security-Policy"] = isSwagger ? SwaggerContentSecurityPolicy : ApiContentSecurityPolicy;
            headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers["Cache-Control"] = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    }
}

public static class HelpersExtensions
{
    /// <summary>Registers the correlation id propagation handler for outgoing HTTP calls.</summary>
    public static IServiceCollection AddPragmaHelpers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHttpContextAccessor();
        services.AddTransient<CorrelationIdDelegatingHandler>();
        return services;
    }

    /// <summary>Adds an HTTP client builder step that forwards X-Correlation-Id.</summary>
    public static IHttpClientBuilder AddCorrelationIdPropagation(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddHttpMessageHandler<CorrelationIdDelegatingHandler>();
    }

    public static IApplicationBuilder UsePragmaHelpers(this IApplicationBuilder app) =>
        app.UseMiddleware<CorrelationIdMiddleware>().UseMiddleware<SecurityHeadersMiddleware>();
}
