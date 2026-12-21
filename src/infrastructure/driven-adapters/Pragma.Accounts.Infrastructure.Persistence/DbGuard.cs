using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pragma.Accounts.Domain.Model.Exceptions;

namespace Pragma.Accounts.Infrastructure.Persistence;

/// <summary>
/// Translates persistence failures to domain exceptions so the entry points never see EF Core or
/// provider types: concurrency conflicts become a 412, everything else a 503.
/// </summary>
internal static class DbGuard
{
    public static async Task<T> RunAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConcurrencyException("The account was modified by another request");
        }
        catch (Exception ex) when (IsDatabaseFailure(ex))
        {
            throw new TechnicalException(ErrorCatalog.DatabaseUnavailable, innerException: ex);
        }
    }

    public static async Task RunVoidAsync(Func<Task> operation) =>
        await RunAsync(async () =>
        {
            await operation().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

    private static bool IsDatabaseFailure(Exception ex) =>
        ex is DbUpdateException or DbException or TimeoutException or RetryLimitExceededException;
}
