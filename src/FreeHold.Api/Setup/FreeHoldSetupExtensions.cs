using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using FreeHold.Api.Controllers;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Disk;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Accessors.Sqlite;
using FreeHold.Core.Accessors.SqlServer;
using FreeHold.Core.Engines;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FreeHold.Api.Setup;

/// <summary>Registers and wires everything the server needs. The test project keeps its own version in step.</summary>
public static class FreeHoldSetupExtensions
{
    public static WebApplicationBuilder AddFreeHold(this WebApplicationBuilder builder)
    {
        // Bind the whole configuration first, then let it decide what is registered.
        var signIn = builder.Configuration.BindValidated<SignInOptions>(SignInOptions.Section);
        var storage = builder.Configuration.BindValidated<StorageOptions>(StorageOptions.Section);
        var database = builder.Configuration.BindValidated<DatabaseOptions>(
            DatabaseOptions.Section,
            options => options.ConnectionString = builder.Configuration.GetConnectionString(DatabaseOptions.Name)
                ?? DefaultConnectionString(options.Provider, storage));

        builder.AddFreeHoldHttp();
        builder.AddFreeHoldSignIn(signIn);
        builder.Services.AddFreeHoldStorage(storage);
        builder.Services.AddFreeHoldDatabase(database);

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ILibraryPathEngine, LibraryPathEngine>();
        builder.Services.AddScoped<IFileManager, FileManager>();
        builder.Services.AddScoped<IThumbnailManager, ThumbnailManager>();
        // In this order, after a SQLite database has been created where there was none.
        builder.Services.AddHostedService<DatabaseTablesCheck>();
        builder.Services.AddHostedService<BinCleanup>();

        return builder;
    }

    public static WebApplication UseFreeHold(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions { StatusCodeSelector = ErrorStatusCodes.Select });
        app.UseStatusCodePages();
        app.UseAuthentication();
        app.UseAuthorization();

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi().AllowAnonymous();
        }

        app.MapControllers().RequireAuthorization();

        return app;
    }

    private static void AddFreeHoldHttp(this WebApplicationBuilder builder)
    {
        builder.Services.AddControllers();
        builder.Services.AddProblemDetails();
        builder.Services.AddOpenApi(options =>
        {
            options.AddDocumentTransformer(ApiDescription.AddSignInAsync);
            options.AddOperationTransformer(ApiDescription.AddUploadBodyAsync);
            options.AddOperationTransformer(ApiDescription.RemoveSignInWhenOpenAsync);
        });
    }

    private static void AddFreeHoldSignIn(this WebApplicationBuilder builder, SignInOptions signIn)
    {
        builder.Services.AddSingleton(new ConnectionDetails(signIn.Authority, signIn.ClientId));

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(bearer =>
        {
            bearer.Authority = signIn.Authority;
            bearer.Audience = signIn.Audience;
            bearer.RequireHttpsMetadata = !builder.Environment.IsDevelopment();

            // Keep the standard claim names, such as "sub".
            bearer.MapInboundClaims = false;
        });

        // A user is known by issuer and subject, so a token without either is no use.
        builder.Services.AddAuthorizationBuilder()
            .SetDefaultPolicy(new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .RequireClaim(UserIdentityExtensions.IssuerClaim)
                .RequireClaim(UserIdentityExtensions.SubjectClaim)
                .Build());
    }

    private static void AddFreeHoldStorage(this IServiceCollection services, StorageOptions storage)
    {
        services.AddSingleton(new UploadLimits(storage.MaxFileBytes, storage.MaxUserBytes));
        services.AddSingleton(new BinRetention(TimeSpan.FromDays(storage.DeletedRetentionDays)));
        services.AddSingleton(new UploadRetention(TimeSpan.FromDays(storage.IncompleteUploadRetentionDays)));
        services.AddSingleton(new DiskStorageSettings(storage.RootPath, storage.MinFreeBytes));
        services.AddSingleton<IFileContentAccessor, DiskFileContentAccessor>();
        services.AddSingleton(new ThumbnailLimits(storage.MaxThumbnailBytes));
        services.AddSingleton<IThumbnailAccessor, DiskThumbnailAccessor>();
    }

    // The server only uses the database; its tables are created separately. SQLite is the exception (see
    // docs/STANDARDS.md).
    private static void AddFreeHoldDatabase(this IServiceCollection services, DatabaseOptions database)
    {
        switch (database.Provider)
        {
            case DatabaseProvider.Sqlite:
                services.AddSingleton<IDatabaseFileAccessor>(_ => new SqliteDatabaseAccessor(
                    SqliteFactory.Instance,
                    new SqliteConnectionStringBuilder(database.ConnectionString).DataSource,
                    ReadSqliteSchema()));
                services.AddHostedService<SqliteDatabaseStartup>();
                services.AddSingleton(_ => CreateSqliteDataSource(database.ConnectionString));
                services.AddSingleton<IUserAccessor, SqliteUserAccessor>();
                services.AddSingleton<IFileIndexAccessor, SqliteFileIndexAccessor>();
                break;
            case DatabaseProvider.PostgreSql:
                services.AddSingleton<DbDataSource>(_ => NpgsqlDataSource.Create(database.ConnectionString));
                services.AddSingleton<IUserAccessor, PostgresUserAccessor>();
                services.AddSingleton<IFileIndexAccessor, PostgresFileIndexAccessor>();
                break;
            case DatabaseProvider.SqlServer:
                services.AddSingleton(_ => SqlClientFactory.Instance.CreateDataSource(database.ConnectionString));
                services.AddSingleton<IUserAccessor, SqlServerUserAccessor>();
                services.AddSingleton<IFileIndexAccessor, SqlServerFileIndexAccessor>();
                break;
            default:
                throw new InvalidOperationException($"Unknown database provider: {database.Provider}.");
        }
    }

    // Only startup creates the file. If it goes while the server runs, calls fail instead of leaving an empty file
    // behind. SQLite only checks references between tables when asked to.
    private static DbDataSource CreateSqliteDataSource(string connectionString) =>
        SqliteFactory.Instance.CreateDataSource(new SqliteConnectionStringBuilder(connectionString)
        {
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
        }.ConnectionString);

    // SQLite is only a file, so it can go beside the stored files: /data/freehold.db in the server's image. The other
    // databases are somewhere else, so their connection string has no default.
    private static string DefaultConnectionString(DatabaseProvider provider, StorageOptions storage) =>
        provider == DatabaseProvider.Sqlite
            ? new SqliteConnectionStringBuilder { DataSource = Path.Combine(storage.RootPath, "freehold.db") }
                .ConnectionString
            : "";

    private static string ReadSqliteSchema()
    {
        using var script = new StreamReader(
            typeof(FreeHoldSetupExtensions).Assembly.GetManifestResourceStream("sqlite-schema.sql")
            ?? throw new InvalidOperationException("The server was built without its SQLite table script."));
        return script.ReadToEnd();
    }

    /// <summary>Reads a settings model and stops the server from starting when it is not valid.</summary>
    private static T BindValidated<T>(this IConfiguration configuration, string section, Action<T>? complete = null)
        where T : class, new()
    {
        var options = configuration.GetSection(section).Get<T>() ?? new T();
        complete?.Invoke(options);

        var errors = new List<ValidationResult>();
        return Validator.TryValidateObject(options, new ValidationContext(options), errors, validateAllProperties: true)
            ? options
            : throw new OptionsValidationException(
                section, typeof(T), errors.Select(error => error.ErrorMessage ?? "A setting is not valid."));
    }
}
