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

    /// <summary>Runs work on a connection and hides the driver's exceptions from callers.</summary>
    public static async Task<T> RunAsync<T>(
        this DbDataSource dataSource,
        Func<DbConnection, Task<T>> work,
        CancellationToken cancellationToken)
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
        catch (Exception exception) when (exception is DbException or TimeoutException)
        {
            throw new DataStoreException("The database call failed.", exception);
        }
    }
}
