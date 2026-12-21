using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Pragma.Accounts.Infrastructure.Persistence;

namespace Pragma.Accounts.Tests.TestSupport;

/// <summary>SQLite in memory with the production EF model: fast checks of the persistence adapter without Docker.</summary>
public sealed class SqliteDb : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly QueryCounter _counter = new();

    private SqliteDb()
    {
    }

    /// <summary>Number of SQL commands executed since the last <see cref="ResetQueryCount"/>.</summary>
    public int QueryCount => _counter.Count;

    internal AccountsDbContext Context { get; private set; } = null!;

    internal static async Task<SqliteDb> CreateAsync(CancellationToken cancellationToken)
    {
        var db = new SqliteDb();
        await db._connection.OpenAsync(cancellationToken);
        db.Context = db.NewContext();
        await db.Context.Database.EnsureCreatedAsync(cancellationToken);
        return db;
    }

    /// <summary>A second context on the same database, to simulate another request or replica.</summary>
    internal AccountsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlite(_connection).AddInterceptors(_counter).Options);

    public void ResetQueryCount() => _counter.Reset();

    public async ValueTask DisposeAsync()
    {
        await Context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    /// <summary>Counts executed commands: the building block to detect N+1 queries in tests.</summary>
    private sealed class QueryCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
