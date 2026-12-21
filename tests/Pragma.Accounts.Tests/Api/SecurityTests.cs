using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Infrastructure.Api;

namespace Pragma.Accounts.Tests.Api;

/// <summary>Deny-by-default, role checks and object-level authorization (anti-IDOR), with the test authentication handler.</summary>
public sealed class AuthorizationTests(AccountsApiFactory factory) : IClassFixture<AccountsApiFactory>
{
    private const string Base = AccountEndpoints.BasePath;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static AccountRequest NewAccount() => new("Ana Perez", "ana.perez@example.com", "SAVINGS", 100m);

    private async Task<string> CreateAs(HttpClient client)
    {
        var response = await client.PostAsJsonAsync(Base, NewAccount(), _ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>(_ct))!.Id;
    }

    [Theory]
    [InlineData("GET", "/api/v1/accounts")]
    [InlineData("GET", "/api/v1/accounts/any")]
    [InlineData("POST", "/api/v1/accounts")]
    [InlineData("PUT", "/api/v1/accounts/any")]
    [InlineData("PATCH", "/api/v1/accounts/any")]
    [InlineData("DELETE", "/api/v1/accounts/any")]
    [InlineData("QUERY", "/api/v1/accounts/search")]
    [InlineData("GET", "/api/v1/accounts/any/credit-score")]
    public async Task EveryBusinessEndpoint_RequiresAuthentication(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        var response = await factory.CreateClient().SendAsync(request, _ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task HealthLive_IsAnonymous() =>
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/health/live", _ct)).StatusCode);

    [Fact]
    public async Task OpenApiDocument_IsAnonymous_WhenEnabled() =>
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/openapi/v1.json", _ct)).StatusCode);

    [Fact]
    public async Task Owner_CanReadOwnAccount_ButAnotherCallerGets403()
    {
        var owner = factory.CreateClientFor("owner-" + Guid.NewGuid().ToString("N"));
        var intruder = factory.CreateClientFor("intruder-" + Guid.NewGuid().ToString("N"));
        var id = await CreateAs(owner);

        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync($"{Base}/{id}", _ct)).StatusCode);
        var denied = await intruder.GetAsync($"{Base}/{id}", _ct);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var problem = JsonDocument.Parse(await denied.Content.ReadAsStringAsync(_ct));
        Assert.Equal(ErrorCatalog.Forbidden.Code, problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Idor_AnotherCallerCannotUpdatePatchOrReadTheCreditScore()
    {
        var owner = factory.CreateClientFor("owner-" + Guid.NewGuid().ToString("N"));
        var intruder = factory.CreateClientFor("intruder-" + Guid.NewGuid().ToString("N"));
        var id = await CreateAs(owner);
        using var put = new HttpRequestMessage(HttpMethod.Put, $"{Base}/{id}") { Content = JsonContent.Create(NewAccount()) };
        put.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"{Base}/{id}") { Content = JsonContent.Create(new AccountPatchRequest("X", null, null, null, null)) };
        patch.Headers.TryAddWithoutValidation("If-Match", "\"1\"");

        Assert.Equal(HttpStatusCode.Forbidden, (await intruder.SendAsync(put, _ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await intruder.SendAsync(patch, _ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await intruder.GetAsync($"{Base}/{id}/credit-score", _ct)).StatusCode);
    }

    [Fact]
    public async Task Listing_DoesNotLeakOtherCallersAccounts()
    {
        var owner = factory.CreateClientFor("owner-" + Guid.NewGuid().ToString("N"));
        var other = factory.CreateClientFor("other-" + Guid.NewGuid().ToString("N"));
        var mine = await CreateAs(owner);
        await CreateAs(other);

        var page = await owner.GetFromJsonAsync<PageResponse<AccountResponse>>(Base, _ct);

        Assert.Equal([mine], page!.Items.Select(a => a.Id));
    }

    [Fact]
    public async Task Admin_CanReadAndListEveryAccount()
    {
        var owner = factory.CreateClientFor("owner-" + Guid.NewGuid().ToString("N"));
        var id = await CreateAs(owner);
        var admin = factory.CreateAdminClient();

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"{Base}/{id}", _ct)).StatusCode);
        var page = await admin.GetFromJsonAsync<PageResponse<AccountResponse>>($"{Base}?limit=100", _ct);
        Assert.Contains(page!.Items, a => a.Id == id);
    }

    [Fact]
    public async Task Delete_IsPrivileged_OwnersAndAnonymousCannot_AdminsCan()
    {
        var owner = factory.CreateClientFor("owner-" + Guid.NewGuid().ToString("N"));
        var id = await CreateAs(owner);

        var byOwner = await owner.DeleteAsync($"{Base}/{id}", _ct);
        var byAdmin = await factory.CreateAdminClient().DeleteAsync($"{Base}/{id}", _ct);

        Assert.Equal(HttpStatusCode.Forbidden, byOwner.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, byAdmin.StatusCode);
    }

    [Fact]
    public async Task ARoleThatIsNotAccountsAdmin_DoesNotGrantDeletion()
    {
        var id = await CreateAs(factory.CreateOwnerClient());

        var response = await factory.CreateClientFor("someone", "Accounts.Reader").DeleteAsync($"{Base}/{id}", _ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AToken_WithoutAnObjectId_IsForbidden()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Oid", " ");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Base, _ct)).StatusCode);
    }

    [Fact]
    public void CallerResolver_ReadsTheLongObjectIdClaim_AndRejectsMissingOnes()
    {
        var withLong = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("http://schemas.microsoft.com/identity/claims/objectidentifier", "oid-long")], "t", "name", "roles"));
        var without = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "x")], "t"));

        Assert.Equal("oid-long", CallerResolver.From(withLong).Id);
        Assert.Throws<ForbiddenException>(() => CallerResolver.From(without));
    }
}

/// <summary>
/// The real Microsoft Entra ID JWT validation pipeline (Microsoft.Identity.Web) with a local signing
/// key instead of the Entra metadata: issuer, audience, lifetime and signature are really validated.
/// </summary>
public sealed class JwtValidationTests(JwtValidationTests.JwtFactory factory) : IClassFixture<JwtValidationTests.JwtFactory>
{
    private const string Tenant = "00000000-0000-0000-0000-000000000001";
    private const string ClientId = "00000000-0000-0000-0000-000000000002";
    private static readonly SymmetricSecurityKey SigningKey = new(new byte[64].Select((_, i) => (byte)(i + 1)).ToArray());
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public sealed class JwtFactory : AccountsApiFactory
    {

        protected override void ConfigureAuthentication(IServiceCollection services) =>
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                // Same validation as production, but keys come from memory instead of the Entra metadata endpoint.
                options.Configuration = new OpenIdConnectConfiguration();
                options.ConfigurationManager = null;

                // Identity.Web resolves valid issuers from the Entra metadata (network); here the single tenant issuer is pinned.
                options.TokenValidationParameters.IssuerValidator = null;
                options.TokenValidationParameters.ValidateIssuer = true;
                options.TokenValidationParameters.ValidIssuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";
                options.TokenValidationParameters.IssuerSigningKey = SigningKey;
                options.TokenValidationParameters.ValidateIssuerSigningKey = true;
                options.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
            });
    }

    private static string Token(
        string? oid = "11111111-1111-1111-1111-111111111111",
        string audience = ClientId,
        string? issuer = null,
        DateTime? expires = null,
        string[]? roles = null,
        SecurityKey? key = null)
    {
        // Microsoft.Identity.Web rejects tokens that carry neither scopes (scp) nor app roles (roles).
        var claims = new Dictionary<string, object> { ["tid"] = Tenant, ["ver"] = "2.0", ["scp"] = "access_as_user" };
        if (oid is not null)
        {
            claims["oid"] = oid;
        }

        if (roles is not null)
        {
            claims["roles"] = roles;
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer ?? $"https://login.microsoftonline.com/{Tenant}/v2.0",
            Audience = audience,
            NotBefore = TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(-10),
            Expires = expires ?? TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(30),
            Claims = claims,
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.HmacSha512),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private async Task<HttpResponseMessage> Get(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AccountEndpoints.BasePath);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await factory.CreateClient().SendAsync(request, _ct);
    }

    [Fact]
    public async Task ValidToken_IsAccepted() => Assert.Equal(HttpStatusCode.OK, (await Get(Token())).StatusCode);

    [Fact]
    public async Task TokenWithNeitherScopesNorRoles_IsRejectedByIdentityWeb()
    {
        var claims = new Dictionary<string, object> { ["tid"] = Tenant, ["oid"] = "33333333-3333-3333-3333-333333333333" };
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0",
            Audience = ClientId,
            Expires = TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(10),
            Claims = claims,
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha512),
        });

        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(token)).StatusCode);
    }

    [Fact]
    public async Task MissingToken_Returns401WithBearerChallenge()
    {
        var response = await Get(null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Bearer");
    }

    [Fact]
    public async Task ExpiredToken_Returns401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Token(expires: TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(-1)))).StatusCode);

    [Fact]
    public async Task TokenForAnotherAudience_Returns401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Token(audience: "api://someone-else"))).StatusCode);

    [Fact]
    public async Task TokenFromAnotherIssuer_Returns401() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(Token(issuer: "https://evil.example.com/v2.0"))).StatusCode);

    [Fact]
    public async Task TokenSignedWithAnotherKey_Returns401() =>
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Get(Token(key: new SymmetricSecurityKey(new byte[64].Select((_, i) => (byte)(200 - i)).ToArray())))).StatusCode);

    [Fact]
    public async Task TokenWithoutOid_IsAuthenticatedButForbidden() =>
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(Token(oid: null))).StatusCode);

    [Fact]
    public async Task AppRole_FlowsFromTheTokenToTheAdminPolicy()
    {
        using var create = new HttpRequestMessage(HttpMethod.Post, AccountEndpoints.BasePath) { Content = JsonContent.Create(new AccountRequest("Ana", "ana@example.com", "SAVINGS", 1m)) };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token());
        var created = await factory.CreateClient().SendAsync(create, _ct);
        var id = (await created.Content.ReadFromJsonAsync<AccountResponse>(_ct))!.Id;

        async Task<HttpStatusCode> Delete(string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, $"{AccountEndpoints.BasePath}/{id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return (await factory.CreateClient().SendAsync(request, _ct)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await Delete(Token()));
        Assert.Equal(HttpStatusCode.NoContent, await Delete(Token(oid: "22222222-2222-2222-2222-222222222222", roles: ["Accounts.Admin"])));
    }

    [Fact]
    public void ValidationParameters_RequireIssuerAudienceLifetimeAndSignature()
    {
        var options = factory.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.True(options.TokenValidationParameters.ValidateAudience);
        Assert.True(options.TokenValidationParameters.ValidateLifetime);
        Assert.True(options.TokenValidationParameters.ValidateIssuer);
        Assert.True(options.TokenValidationParameters.RequireSignedTokens);
        Assert.Equal("roles", options.TokenValidationParameters.RoleClaimType);
        Assert.False(options.MapInboundClaims);
    }
}
