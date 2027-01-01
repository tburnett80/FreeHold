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

    /// <summary>
    /// Accepts a provider reached over plain HTTP, as on a home network without a certificate. Tokens then cross that
    /// network unprotected.
    /// </summary>
    public bool AllowHttp { get; set; }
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

    /// <summary>The name of the optional connection string that updates to the tables are made with.</summary>
    public const string UpdatesName = "FreeHoldUpdates";

    /// <summary>
    /// For an account that may change the tables. Null: updates use <see cref="ConnectionString"/>. SQLite has no
    /// accounts, so it does not use this.
    /// </summary>
    public string? UpdatesConnectionString { get; set; }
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

/// <summary>Who may use the server.</summary>
public sealed class AccessOptions
{
    public const string Section = "Access";

    /// <summary>False lets anyone who can sign in use the server.</summary>
    public bool RequireApproval { get; set; } = true;

    /// <summary>How many days a removed user's data is kept before it is erased.</summary>
    [Range(0, 3650)]
    public int RemovedRetentionDays { get; set; } = 30;
}

/// <summary>The people who run the server. There are none unless they are named here.</summary>
public sealed class AdminOptions
{
    public const string Section = "Admin";

    /// <summary>Their subjects at the sign-in provider.</summary>
    public string[] Subjects { get; set; } = [];

    /// <summary>Their email addresses, which the provider must have verified.</summary>
    public string[] Emails { get; set; } = [];

    /// <summary>The client the admin page signs in as. Unset, the apps' client.</summary>
    public string? ClientId { get; set; }
}

/// <summary>The web app at /app/, where users see their own data.</summary>
public sealed class WebOptions
{
    public const string Section = "Web";

    /// <summary>The client it signs in as. Unset, the admin page's client.</summary>
    public string? ClientId { get; set; }
}

/// <summary>Limits on contacts and calendar entries.</summary>
public sealed class SyncOptions
{
    public const string Section = "Sync";

    // A record is held whole in memory. As base64 in a request, 20 MB still fits the web server's own limit.
    [Range(1, 20 * 1024 * 1024)]
    public int MaxRecordBytes { get; set; } = 10 * 1024 * 1024;
}
