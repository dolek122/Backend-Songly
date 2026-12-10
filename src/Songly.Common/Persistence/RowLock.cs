using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Songly.Common.Persistence;

/// <summary>
/// Reading a row to decide on it, with the row locked until the transaction ends (original ADR 0052):
/// <c>SELECT … FOR NO KEY UPDATE</c>. A decision that checks a row's state and then changes it — an appeal
/// against a ban, a suspension — otherwise lets two requests sent at once both see the same starting state,
/// and both decide. With the lock the second waits for the first to commit, sees the new state, and answers
/// exactly as it would to clicks one after another.
/// </summary>
/// <remarks>
/// <para>
/// EF Core has no locking hint, so the query carries a tag and <see cref="RowLockInterceptor"/> appends the
/// clause to its SQL. <c>FOR NO KEY UPDATE</c>, not <c>FOR UPDATE</c>: it does not block rows of other tables
/// inserted with a foreign key to this one, and the decisions never change a key.
/// </para>
/// <para>
/// A lock is held only until the transaction ends, and a query outside one is its own transaction — the
/// lock would be released before the decision is written. So a locked read outside a transaction throws
/// instead of quietly protecting nothing.
/// </para>
/// </remarks>
public static class RowLock
{
    internal const string Tag = "songly:row-lock";

    /// <summary>Locks the rows this query reads until the current transaction ends.</summary>
    public static IQueryable<T> ForNoKeyUpdate<T>(this IQueryable<T> query) => query.TagWith(Tag);
}

/// <summary>Appends <c>FOR NO KEY UPDATE</c> to the queries <see cref="RowLock.ForNoKeyUpdate{T}"/> tagged.</summary>
internal sealed class RowLockInterceptor : DbCommandInterceptor
{
    private const string Marker = "-- " + RowLock.Tag;

    public static readonly RowLockInterceptor Instance = new();

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Apply(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Apply(command);
        return ValueTask.FromResult(result);
    }

    private static void Apply(DbCommand command)
    {
        if (!command.CommandText.StartsWith(Marker, StringComparison.Ordinal))
        {
            return;
        }

        // An ambient TransactionScope (ModuleTransaction) enlists the connection without setting the command's
        // transaction, so both count.
        if (command.Transaction is null && System.Transactions.Transaction.Current is null)
        {
            throw new InvalidOperationException("A row lock outside a transaction is released at once — open a transaction around the decision");
        }

        command.CommandText = command.CommandText.TrimEnd().TrimEnd(';') + " FOR NO KEY UPDATE";
    }
}
