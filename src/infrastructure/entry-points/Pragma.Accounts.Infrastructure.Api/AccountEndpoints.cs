using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>
/// Account endpoints: GET, POST, PUT, PATCH, DELETE and the QUERY method (search with a body,
/// IETF draft httpbis-safe-method-w-body). Every route requires authentication (deny by default).
/// </summary>
public static class AccountEndpoints
{
    public const string BasePath = "/api/v1/accounts";
    private const int DefaultLimit = 20;

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var group = routes.MapGroup(BasePath)
            .WithTags("Accounts")
            .RequireRateLimiting(RateLimitSettings.PolicyName)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        group.MapGet("/", ListAsync).WithName("ListAccounts");
        group.MapGet("/{id}", FindByIdAsync).WithName("GetAccount").ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/", CreateAsync).WithName("CreateAccount")
            .AddEndpointFilter<IdempotencyFilter>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        group.MapPut("/{id}", UpdateAsync).WithName("UpdateAccount").ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        group.MapPatch("/{id}", PatchAsync).WithName("PatchAccount").ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        group.MapDelete("/{id}", DeleteAsync).WithName("DeleteAccount")
            .RequireAuthorization(Policies.AccountsAdmin)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        group.MapMethods("/search", ["QUERY"], SearchAsync).WithName("SearchAccounts")
            .AddEndpointFilter(new FeatureGateFilter(FeatureNames.AccountSearch));
        group.MapGet("/{id}/credit-score", CreditScoreAsync).WithName("GetCreditScore")
            .AddEndpointFilter(new FeatureGateFilter(FeatureNames.CreditScore))
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        if (routes.ServiceProvider.GetRequiredService<IOptions<OpenApiSettings>>().Value.Enabled)
        {
            routes.MapOpenApi(ApiServiceCollectionExtensions.OpenApiDocumentPath).AllowAnonymous();
        }

        return routes;
    }

    internal static async Task<Ok<PageResponse<AccountResponse>>> ListAsync(
        ClaimsPrincipal user,
        [FromServices] ListAccountsUseCase useCase,
        CancellationToken ct,
        [FromQuery] int limit = DefaultLimit,
        [FromQuery] string? cursor = null)
    {
        var page = await useCase.ExecuteAsync(CallerResolver.From(user), Cursor.Decode(cursor), limit, ct).ConfigureAwait(false);
        return TypedResults.Ok(AccountRestMapper.ToResponse(page));
    }

    internal static async Task<Ok<AccountResponse>> FindByIdAsync(
        string id, ClaimsPrincipal user, HttpContext http, [FromServices] GetAccountUseCase useCase, CancellationToken ct)
    {
        var account = await useCase.ExecuteAsync(id, CallerResolver.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(account.Revision);
        return TypedResults.Ok(AccountRestMapper.ToResponse(account.Value));
    }

    internal static async Task<Results<Created<AccountResponse>, ValidationProblem>> CreateAsync(
        [FromBody] AccountRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] CreateAccountUseCase useCase,
        CancellationToken ct)
    {
        var errors = RequestValidator.Validate(request);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var created = await useCase.ExecuteAsync(AccountRestMapper.ToNewAccount(request), CallerResolver.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(created.Revision);
        return TypedResults.Created($"{BasePath}/{created.Value.Id.Value}", AccountRestMapper.ToResponse(created.Value));
    }

    internal static async Task<Results<Ok<AccountResponse>, ValidationProblem>> UpdateAsync(
        string id,
        [FromBody] AccountRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] UpdateAccountUseCase useCase,
        CancellationToken ct)
    {
        var errors = RequestValidator.Validate(request);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var revision = ETags.ParseIfMatch(http.Request, required: true)!.Value;
        var updated = await useCase.ExecuteAsync(id, AccountRestMapper.ToChanges(request), revision, CallerResolver.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(updated.Revision);
        return TypedResults.Ok(AccountRestMapper.ToResponse(updated.Value));
    }

    internal static async Task<Results<Ok<AccountResponse>, ValidationProblem>> PatchAsync(
        string id,
        [FromBody] AccountPatchRequest request,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var errors = RequestValidator.Validate(request);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var revision = ETags.ParseIfMatch(http.Request, required: true)!.Value;
        var patched = await useCase.ExecuteAsync(id, AccountRestMapper.ToDomain(request), revision, CallerResolver.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(patched.Revision);
        return TypedResults.Ok(AccountRestMapper.ToResponse(patched.Value));
    }

    internal static async Task<NoContent> DeleteAsync(
        string id, ClaimsPrincipal user, HttpContext http, [FromServices] DeleteAccountUseCase useCase, CancellationToken ct)
    {
        var revision = ETags.ParseIfMatch(http.Request, required: false);
        await useCase.ExecuteAsync(id, revision, CallerResolver.From(user), ct).ConfigureAwait(false);
        return TypedResults.NoContent();
    }

    internal static async Task<Ok<PageResponse<AccountResponse>>> SearchAsync(
        [FromBody] AccountSearchRequest request,
        ClaimsPrincipal user,
        [FromServices] SearchAccountsUseCase useCase,
        CancellationToken ct,
        [FromQuery] int limit = DefaultLimit,
        [FromQuery] string? cursor = null)
    {
        var page = await useCase.ExecuteAsync(AccountRestMapper.ToDomain(request), CallerResolver.From(user), Cursor.Decode(cursor), limit, ct)
            .ConfigureAwait(false);
        return TypedResults.Ok(AccountRestMapper.ToResponse(page));
    }

    internal static async Task<Ok<CreditScoreResponse>> CreditScoreAsync(
        string id, ClaimsPrincipal user, [FromServices] GetCreditScoreUseCase useCase, CancellationToken ct)
    {
        var score = await useCase.ExecuteAsync(id, CallerResolver.From(user), ct).ConfigureAwait(false);
        return TypedResults.Ok(AccountRestMapper.ToResponse(score));
    }

    private static ValidationProblem Validation(Dictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(
            errors,
            title: ErrorCatalog.ValidationError.DefaultMessage,
            extensions: new Dictionary<string, object?> { ["code"] = ErrorCatalog.ValidationError.Code });
}
