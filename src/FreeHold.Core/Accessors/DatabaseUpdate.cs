using System.Text.RegularExpressions;

namespace FreeHold.Core.Accessors;

/// <summary>One change to the tables of an existing database, written for one kind of database.</summary>
/// <param name="Number">The number the database has once it is applied. The first tables are number 1.</param>
public sealed partial record DatabaseUpdate(int Number, string Name, IReadOnlyList<string> Statements)
{
    /// <summary>
    /// Stands in a statement for the account the server signs in with. Such a statement gives that account its rights,
    /// so it is left out where the updates run as the same account.
    /// </summary>
    public const string ServerAccount = "{server_account}";

    /// <summary>
    /// Takes a script apart into its statements. Each ends with a semicolon at the end of a line, and comments start
    /// with two hyphens.
    /// </summary>
    public static DatabaseUpdate Parse(int number, string name, string script) => new(
        number,
        name,
        [
            .. StatementEnd().Split(Comment().Replace(script, ""))
                .Select(statement => statement.Trim())
                .Where(statement => statement.Length > 0),
        ]);

    [GeneratedRegex("--.*")]
    private static partial Regex Comment();

    [GeneratedRegex(@";[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex StatementEnd();
}
