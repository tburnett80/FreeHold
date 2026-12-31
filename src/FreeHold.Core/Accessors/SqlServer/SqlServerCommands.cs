using System.Data.Common;

namespace FreeHold.Core.Accessors.SqlServer;

/// <summary>Shared ADO.NET steps for the SQL Server accessors.</summary>
internal static class SqlServerCommands
{
    public static DbCommand CreateCommand(
        this DbConnection connection,
        string sql,
        DbTransaction? transaction,
        params ReadOnlySpan<(string Name, object Value)> parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private const int MaxAttempts = 4;

    /// <summary>
    /// Runs work on a connection and hides the driver's exceptions from callers. SQL Server ends a deadlock by rolling
    /// back one of those in it, so that one is run again. The work must therefore commit at most once, as its last step.
    /// </summary>
    public static async Task<T> RunAsync<T>(
        this DbDataSource dataSource,
        Func<DbConnection, Task<T>> work,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                return await work(connection);
            }
            catch (DbException exception) when (cancellationToken.IsCancellationRequested)
            {
                // The driver can report a cancelled call as a database error.
                throw new OperationCanceledException("The database call was cancelled.", exception, cancellationToken);
            }
            catch (DbException exception) when (attempt < MaxAttempts && IsDeadlock(exception))
            {
                // Uneven pauses, so that the two do not meet again.
                await Task.Delay(Random.Shared.Next(10, 50) * attempt, cancellationToken);
            }
            catch (Exception exception) when (exception is DbException or TimeoutException)
            {
                throw new DataStoreException("The database call failed.", exception);
            }
        }
    }

    // This project has no reference to the driver, which puts SQL Server's error number here. 1205 is a deadlock.
    private static bool IsDeadlock(DbException exception) => exception.Data["HelpLink.EvtID"] is "1205";
}
