using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>Authorization policy names.</summary>
public static class Policies
{
    /// <summary>Requires the Accounts.Admin app role (claim "roles"). Used by privileged operations.</summary>
    public const string AccountsAdmin = "AccountsAdmin";
}

/// <summary>App roles defined in the Microsoft Entra app registration.</summary>
public static class Roles
{
    public const string Admin = "Accounts.Admin";
}

/// <summary>Microsoft Entra ID settings (section "AzureAd"). Validated at startup.</summary>
public sealed class AzureAdSettings
{
    public const string Section = "AzureAd";

    [Required]
    [Url]
    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    /// <summary>Directory (tenant) id of the API app registration.</summary>
    [Required]
    public string TenantId { get; set; } = string.Empty;

    /// <summary>Application (client) id of the API app registration. Tokens must be issued for it.</summary>
    [Required]
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Accepted audience. Defaults to the client id and api://client-id when empty.</summary>
    public string? Audience { get; set; }
}

/// <summary>Resolves the <see cref="Caller"/> from the validated token.</summary>
public static class CallerResolver
{
    private const string ObjectIdClaim = "oid";
    private const string ObjectIdLongClaim = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    public static Caller From(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var oid = user.FindFirst(ObjectIdClaim)?.Value ?? user.FindFirst(ObjectIdLongClaim)?.Value;
        return string.IsNullOrWhiteSpace(oid)
            ? throw new ForbiddenException("The token does not carry an object id (oid) claim")
            : new Caller(oid, user.IsInRole(Roles.Admin));
    }
}

/// <summary>CORS settings (section "Cors"): an explicit list of allowed origins, never a wildcard.</summary>
public sealed class CorsSettings : IValidatableObject
{
    public const string Section = "Cors";
    public const string PolicyName = "accounts";

    public string[] AllowedOrigins { get; set; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var origin in AllowedOrigins)
        {
            if (origin.Trim() == "*" || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || uri.PathAndQuery != "/")
            {
                yield return new ValidationResult(
                    $"Cors:AllowedOrigins entry '{origin}' must be an absolute http(s) origin without path; wildcards are not allowed",
                    [nameof(AllowedOrigins)]);
            }
        }
    }
}

internal static class SecurityServiceCollectionExtensions
{
    /// <summary>
    /// Microsoft Entra ID JWT bearer authentication (issuer, audience and lifetime validated by
    /// Microsoft.Identity.Web), deny-by-default fallback policy and the admin app-role policy.
    /// </summary>
    public static IServiceCollection AddAccountsSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AzureAdSettings>()
            .Bind(configuration.GetSection(AzureAdSettings.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddMicrosoftIdentityWebApiAuthentication(configuration, AzureAdSettings.Section);

        // Keep short claim names ("oid", "roles") and make IsInRole read the app roles.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters.RoleClaimType = "roles";
            options.TokenValidationParameters.NameClaimType = "name";
        });

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.AccountsAdmin, policy => policy.RequireRole(Roles.Admin));
        return services;
    }

    /// <summary>CORS with an explicit origin list from configuration. Without origins no cross-origin call is allowed.</summary>
    public static IServiceCollection AddAccountsCors(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CorsSettings>()
            .Bind(configuration.GetSection(CorsSettings.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddCors();
        services.AddOptions<CorsOptions>().Configure<IOptions<CorsSettings>>((cors, settings) =>
            cors.AddPolicy(CorsSettings.PolicyName, policy =>
            {
                var origins = settings.Value.AllowedOrigins;
                if (origins.Length > 0)
                {
                    policy.WithOrigins(origins)
                        .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE", "QUERY")
                        .WithHeaders("Authorization", "Content-Type", "If-Match", "Idempotency-Key", "X-Correlation-Id")
                        .WithExposedHeaders("ETag", "Location", "X-Correlation-Id", "Retry-After", "Idempotent-Replayed")
                        .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
                }
            }));
        return services;
    }
}
