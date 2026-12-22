using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>
/// Idempotency-Key support for POST. The first request reserves the key (unique constraint), runs and
/// stores its response; a retry with the same key and body gets the stored response, the same key with
/// another body is rejected (422) and a retry while the first is still running gets a 409.
/// If no <see cref="IIdempotencyStore"/> is registered the header is ignored.
/// </summary>
internal sealed partial class IdempotencyFilter : IEndpointFilter
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayHeaderName = "Idempotent-Replayed";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var http = context.HttpContext;
        var key = http.Request.Headers[HeaderName].ToString();
        var store = http.RequestServices.GetService<IIdempotencyStore>();
        if (store is null || string.IsNullOrEmpty(key))
        {
            return await next(context).ConfigureAwait(false);
        }

        if (!ValidKey().IsMatch(key))
        {
            throw new BusinessException(
                ErrorCatalog.ValidationError, "Idempotency-Key must be 1 to 128 characters: letters, digits, '-', '_', '.' or ':'");
        }

        var owner = CallerResolver.From(http.User).Id;
        var hash = RequestHash(context.Arguments);
        if (!await store.TryReserveAsync(owner, key, hash, http.RequestAborted).ConfigureAwait(false))
        {
            return await ReplayAsync(http, store, owner, key, hash).ConfigureAwait(false);
        }

        try
        {
            var result = await next(context).ConfigureAwait(false);
            // Handlers return a Results<...> union: unwrap it to see the concrete outcome.
            var outcome = result is INestedHttpResult nested ? nested.Result : result;
            if (outcome is Created<AccountResponse> created)
            {
                var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
                await store.CompleteAsync(owner, key, StatusCodes.Status201Created, JsonSerializer.Serialize(created.Value, json), created.Location, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            else
            {
                // Validation problems and other non-created outcomes must stay retryable.
                await store.ReleaseAsync(owner, key, CancellationToken.None).ConfigureAwait(false);
            }

            return result;
        }
        catch
        {
            await store.ReleaseAsync(owner, key, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IResult> ReplayAsync(HttpContext http, IIdempotencyStore store, string owner, string key, string hash)
    {
        var existing = await store.FindAsync(owner, key, http.RequestAborted).ConfigureAwait(false);
        if (existing is null || existing.StatusCode is null)
        {
            throw new BusinessException(ErrorCatalog.IdempotencyRequestInProgress);
        }

        if (!string.Equals(existing.RequestHash, hash, StringComparison.Ordinal))
        {
            throw new BusinessException(ErrorCatalog.IdempotencyKeyReused);
        }

        AccountMetrics.IdempotentReplays.Add(1);
        http.Response.Headers[ReplayHeaderName] = "true";
        if (existing.Location is not null)
        {
            http.Response.Headers.Location = existing.Location;
        }

        // A creation always yields version 1.
        http.Response.Headers.ETag = ETags.Format(new Revision("1"));
        return Results.Content(existing.ResponseBody ?? string.Empty, "application/json", Encoding.UTF8, existing.StatusCode);
    }

    private static string RequestHash(IList<object?> arguments)
    {
        var body = arguments.OfType<AccountRequest>().FirstOrDefault();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)));
        return Convert.ToHexStringLower(bytes);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_\-.:]{1,128}$")]
    private static partial Regex ValidKey();
}
