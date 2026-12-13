using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Fleet.Tests;

/// <summary>Records the text of every command the context sends.</summary>
public sealed class CommandCounter : DbCommandInterceptor
{
    private readonly List<string> commands = [];

    public int Total { get { lock (commands) return commands.Count; } }

    public IReadOnlyList<string> Commands { get { lock (commands) return [.. commands]; } }

    public int Count(string fragment) { lock (commands) return commands.Count(x => x.Contains(fragment, StringComparison.Ordinal)); }

    public void Reset() { lock (commands) commands.Clear(); }

    private void Record(DbCommand command) { lock (commands) commands.Add(command.CommandText); }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}
