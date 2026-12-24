using System.Data.Common;

namespace FreeHold.Core.Accessors.Postgres;

/// <summary>Shared ADO.NET steps for the PostgreSQL accessors.</summary>
internal static class PostgresCommands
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
        catch (Exception exception) when (exception is DbException or TimeoutException)
        {
            throw new DataStoreException("The database call failed.", exception);
        }
    }
}
