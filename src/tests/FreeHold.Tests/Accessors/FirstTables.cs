using Microsoft.Data.Sqlite;

namespace FreeHold.Tests.Accessors;

/// <summary>The frozen tables of number 1, from Fixtures/.</summary>
internal static class FirstTables
{
    public static string Script(string name)
    {
        using var script = new StreamReader(
            typeof(FirstTables).Assembly.GetManifestResourceStream($"fixtures/{name}.sql")!);
        return script.ReadToEnd();
    }

    /// <summary>A database as 0.5.4 left it, with a user and a file.</summary>
    public static async Task CreateSqliteAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;" + Script("sqlite-1") + """
            INSERT INTO users (public_id, issuer, subject, status, created_at, list_id)
            VALUES ('11111111-1111-1111-1111-111111111111', 'issuer', 'subject', 'approved', '2026-12-31T00:00:00+00:00', '44444444-4444-4444-4444-444444444444');
            INSERT INTO files (user_id, public_id, storage_key, name, content_type, size_bytes, sha256, created_at, version)
            VALUES (1, '22222222-2222-2222-2222-222222222222', '33333333-3333-3333-3333-333333333333', 'a.jpg', 'image/jpeg', 3, 'abababababababababababababababababababababababababababababababab', '2026-12-31T00:00:00+00:00', 1);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
