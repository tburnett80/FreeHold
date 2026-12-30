using System.ComponentModel.DataAnnotations;

namespace FreeHold.Api.Setup;

/// <summary>The OpenID Connect provider whose tokens the server accepts.</summary>
public sealed class SignInOptions
{
    public const string Section = "Authentication";

    /// <summary>The provider's issuer address.</summary>
    [Required, Url]
    public string Authority { get; set; } = "";

    /// <summary>The audience a token must be issued for.</summary>
    [Required]
    public string Audience { get; set; } = "";

    /// <summary>The client the mobile apps sign in as at the provider. The server tells it to them.</summary>
    [Required]
    public string ClientId { get; set; } = "";
}

public enum DatabaseProvider
{
    Sqlite,
    PostgreSql,
    SqlServer,
}

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    public DatabaseProvider Provider { get; set; } = DatabaseProvider.Sqlite;

    /// <summary>The name of the connection string in configuration. Only SQLite has a default.</summary>
    public const string Name = "FreeHold";

    [Required(ErrorMessage = $"ConnectionStrings:{Name} is not set.")]
    public string ConnectionString { get; set; } = "";
}

public sealed class StorageOptions
{
    public const string Section = "Storage";

    private const long Gibibyte = 1024L * 1024 * 1024;

    /// <summary>Folder on a mounted volume that holds all file content.</summary>
    [Required]
    public string RootPath { get; set; } = "";

    /// <summary>The largest file a user can upload.</summary>
    [Range(1, long.MaxValue)]
    public long MaxFileBytes { get; set; } = 1 * Gibibyte;

    /// <summary>The most a user can store in total, unless they have a limit of their own.</summary>
    [Range(1, long.MaxValue)]
    public long MaxUserBytes { get; set; } = 10 * Gibibyte;

    /// <summary>The largest thumbnail kept for a file. Thumbnails do not count towards a user's limit.</summary>
    [Range(1, long.MaxValue)]
    public long MaxThumbnailBytes { get; set; } = 256 * 1024;

    /// <summary>How many days a deleted file stays in the bin before it is erased.</summary>
    [Range(1, 3650)]
    public int DeletedRetentionDays { get; set; } = 30;

    /// <summary>How many days an incomplete upload is kept, to be continued.</summary>
    [Range(1, 3650)]
    public int IncompleteUploadRetentionDays { get; set; } = 7;

    /// <summary>Uploads that would leave less free disk space than this are refused.</summary>
    [Range(0, long.MaxValue)]
    public long MinFreeBytes { get; set; } = 1 * Gibibyte;
}
