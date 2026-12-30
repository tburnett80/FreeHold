using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Npgsql;

namespace FreeHold.Tests.Accessors;

/// <summary>
/// Answers commands with prepared results, in order, and records what was sent. It does not check the SQL itself;
/// that needs integration tests against the real database.
/// </summary>
public sealed class FakeDatabase(params object?[] results) : DbDataSource
{
    private readonly Queue<object?> _results = new(results);

    /// <summary>Commands and transaction steps, in the order they ran.</summary>
    public List<string> Log { get; } = [];

    public Action? BeforeRun { get; init; }

    public List<Dictionary<string, object?>> Parameters { get; } = [];

    public override string ConnectionString => "";

    public static DataTable Rows(params object?[][] rows)
    {
        var table = new DataTable();
        for (var column = 0; column < (rows.Length > 0 ? rows[0].Length : 0); column++)
        {
            table.Columns.Add(null, rows[0][column]?.GetType() ?? typeof(long));
        }

        foreach (var row in rows)
        {
            table.Rows.Add(row);
        }

        return table;
    }

    protected override DbConnection CreateDbConnection() => new Connection(this);

    private object? Run(DbCommand command)
    {
        BeforeRun?.Invoke();
        Log.Add(command.CommandText);
        Parameters.Add(command.Parameters.Cast<DbParameter>().ToDictionary(p => p.ParameterName, p => p.Value));
        var result = _results.Dequeue();
        return result is Exception exception ? throw exception : result;
    }

    private sealed class Connection(FakeDatabase database) : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        public override void Open()
        {
        }

        public override void Close()
        {
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            database.Log.Add("BEGIN");
            return new Transaction(database, this);
        }

        protected override DbCommand CreateDbCommand() => new Command(database);
    }

    private sealed class Transaction(FakeDatabase database, DbConnection connection) : DbTransaction
    {
        private bool _committed;

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
            _committed = true;
            database.Log.Add("COMMIT");
        }

        public override void Rollback() => database.Log.Add("ROLLBACK");

        protected override void Dispose(bool disposing)
        {
            if (!_committed)
            {
                Rollback();
            }
        }
    }

    private sealed class Command(FakeDatabase database) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection { get; } = new NpgsqlCommand().Parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override void Prepare()
        {
        }

        public override int ExecuteNonQuery()
        {
            // A number prepared for the command is the rows it changed.
            return database.Run(this) is int rows ? rows : 1;
        }

        public override object? ExecuteScalar() => database.Run(this);

        protected override DbParameter CreateDbParameter() => new NpgsqlParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            ((DataTable)database.Run(this)!).CreateDataReader();
    }
}
