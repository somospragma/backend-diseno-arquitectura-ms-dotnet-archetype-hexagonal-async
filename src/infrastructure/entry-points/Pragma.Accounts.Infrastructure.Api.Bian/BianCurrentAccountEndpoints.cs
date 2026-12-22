using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Api.Bian;

/// <summary>
/// BIAN v14 Service Domain CurrentAccount, Control Record CurrentAccountFacility: the four operations of the
/// official contract (contracts/bian/CurrentAccount.yaml), mounted under /bian/v14. Authentication, rate limiting,
/// validation and RFC 7807 errors are the ones of the REST entry point. The routes are not part of the REST OpenAPI document.
/// </summary>
public static class BianCurrentAccountEndpoints
{
    public const string MountPath = "/bian/v14";
    public const string InitiateRoute = "/CurrentAccount/Initiate";
    public const string UpdateRoute = "/CurrentAccount/{currentaccountid}/Update";
    public const string ControlRoute = "/CurrentAccount/{currentaccountid}/Control";
    public const string RetrieveRoute = "/CurrentAccount/{currentaccountid}/Retrieve";
    public const string InitiateOperation = "CurrentAccountFacility/Initiate";
    public const string UpdateOperation = "CurrentAccountFacility/Update";
    public const string ControlOperation = "CurrentAccountFacility/Control";
    public const string RetrieveOperation = "CurrentAccountFacility/Retrieve";

    // profile:bian
    public static IEndpointRouteBuilder MapBianCurrentAccountEndpoints(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        var group = routes.MapGroup(MountPath)
            .WithTags("BIAN CurrentAccount")
            .RequireRateLimiting(RateLimitSettings.PolicyName)
            .ExcludeFromDescription();
        group.MapPost(InitiateRoute, InitiateAsync).WithName(InitiateOperation);
        group.MapPut(UpdateRoute, UpdateAsync).WithName(UpdateOperation);
        group.MapPut(ControlRoute, ControlAsync).WithName(ControlOperation);
        group.MapGet(RetrieveRoute, RetrieveAsync).WithName(RetrieveOperation);
        return routes;
    }

    internal static async Task<Results<Ok<CurrentAccountFacilityDto>, ValidationProblem>> InitiateAsync(
        [FromBody] CurrentAccountFacilityDto body,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] CreateAccountUseCase useCase,
        CancellationToken ct)
    {
        var (request, errors) = BianMapper.ToInitiate(body);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var created = await useCase.ExecuteAsync(AccountRestMapper.ToNewAccount(request), CallerResolver.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(created.Revision);
        return TypedResults.Ok(BianMapper.ToDto(created.Value));
    }

    internal static async Task<Results<Ok<CurrentAccountFacilityDto>, ValidationProblem>> UpdateAsync(
        string currentaccountid,
        [FromBody] CurrentAccountFacilityDto body,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] GetAccountUseCase reader,
        [FromServices] PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var (request, errors) = BianMapper.ToUpdate(body);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var caller = CallerResolver.From(user);
        var current = await reader.ExecuteAsync(currentaccountid, caller, ct).ConfigureAwait(false);
        var updated = await useCase.ExecuteAsync(currentaccountid, AccountRestMapper.ToDomain(request), current.Revision, caller, ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(updated.Revision);
        return TypedResults.Ok(BianMapper.ToDto(updated.Value));
    }

    internal static async Task<Results<Ok<CurrentAccountFacilityDto>, ValidationProblem>> ControlAsync(
        string currentaccountid,
        [FromBody] CurrentAccountFacilityDto body,
        ClaimsPrincipal user,
        HttpContext http,
        [FromServices] GetAccountUseCase reader,
        [FromServices] PatchAccountUseCase useCase,
        CancellationToken ct)
    {
        var (request, errors) = BianMapper.ToControl(body);
        if (errors.Count > 0)
        {
            return Validation(errors);
        }

        var caller = CallerResolver.From(user);
        var current = await reader.ExecuteAsync(currentaccountid, caller, ct).ConfigureAwait(false);
        var controlled = await useCase.ExecuteAsync(currentaccountid, AccountRestMapper.ToDomain(request), current.Revision, caller, ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(controlled.Revision);
        return TypedResults.Ok(BianMapper.ToDto(controlled.Value));
    }

    internal static async Task<Ok<CurrentAccountFacilityDto>> RetrieveAsync(
        string currentaccountid, ClaimsPrincipal user, HttpContext http, [FromServices] GetAccountUseCase useCase, CancellationToken ct)
    {
        var account = await useCase.ExecuteAsync(currentaccountid, CallerResolver.From(user), ct).ConfigureAwait(false);
        http.Response.Headers.ETag = ETags.Format(account.Revision);
        return TypedResults.Ok(BianMapper.ToDto(account.Value));
    }

    private static ValidationProblem Validation(Dictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(
            errors,
            title: ErrorCatalog.ValidationError.DefaultMessage,
            extensions: new Dictionary<string, object?> { ["code"] = ErrorCatalog.ValidationError.Code });
}
