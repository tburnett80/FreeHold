using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Reflection;
using FreeHold.Api.Controllers;
using FreeHold.Api.Http;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Disk;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Accessors.Sqlite;
using FreeHold.Core.Accessors.SqlServer;
using FreeHold.Core.Engines;
using FreeHold.Core.Managers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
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
            options =>
            {
                options.ConnectionString = builder.Configuration.GetConnectionString(DatabaseOptions.Name)
                    ?? DefaultConnectionString(options.Provider, storage);
                options.UpdatesConnectionString =
                    builder.Configuration.GetConnectionString(DatabaseOptions.UpdatesName);
            });

        var access = builder.Configuration.BindValidated<AccessOptions>(AccessOptions.Section);
        var admins = builder.Configuration.BindValidated<AdminOptions>(AdminOptions.Section);
        var sync = builder.Configuration.BindValidated<SyncOptions>(SyncOptions.Section);
        var web = builder.Configuration.BindValidated<WebOptions>(WebOptions.Section);

        builder.AddFreeHoldHttp();
        builder.AddFreeHoldSignIn(signIn);
        builder.Services.AddFreeHoldStorage(storage);
        builder.Services.AddFreeHoldDatabase(database);

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ILibraryPathEngine, LibraryPathEngine>();
        builder.Services.AddFreeHoldAccess(access, admins, signIn);
        builder.Services.AddFreeHoldWeb(web);
        builder.Services.AddSingleton(new SyncLimits(sync.MaxRecordBytes));
        builder.Services.AddScoped<ILimitEngine, LimitEngine>();
        builder.Services.AddScoped<IFileManager, FileManager>();
        builder.Services.AddScoped<ISyncManager, SyncManager>();
        builder.Services.AddScoped<IFolderManager, FolderManager>();
        builder.Services.AddScoped<IThumbnailManager, ThumbnailManager>();
        builder.Services.AddScoped<IReplacedCopyEngine, ReplacedCopyEngine>();
        builder.Services.AddScoped<IEncryptionManager, EncryptionManager>();
        builder.Services.AddSingleton<IAgeEngine, AgeEngine>();
        builder.Services.AddSingleton<EncryptionProblems>();
        // In this order, after a SQLite database has been created where there was none.
        builder.Services.AddSingleton<IDatabaseUpdateManager, DatabaseUpdateManager>();
        builder.Services.AddHostedService<DatabaseUpdateStartup>();
        builder.Services.AddHostedService<BinCleanup>();
        builder.Services.AddHostedService<EncryptionWorker>();

        // Last, as it stands in front of what is registered above.
        if (builder.Configuration.GetValue<bool>(Microsoft.Extensions.Hosting.Extensions.TelemetryEnabledSetting))
        {
            builder.Services.AddFreeHoldTelemetry(database.Provider);
        }

        return builder;
    }

    public static WebApplication UseFreeHold(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions { StatusCodeSelector = ErrorStatusCodes.Select });
        // After the handler, so that what a failed request had buffered is dropped before the error is written.
        app.UseOwnResponseBuffers();
        app.Services.GetRequiredService<LargeRequestGate>().Clear();
        app.UseStatusCodePages();
        app.UsePages();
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
        // A byte[] is one value. Checked element by element, a record of 10 MB takes hundreds of MB.
        builder.Services.AddControllers(options =>
            options.ModelMetadataDetailsProviders.Add(new SuppressChildValidationMetadataProvider(typeof(byte[]))));
        builder.Services.AddSingleton(services => new LargeRequestGate(
            services.GetRequiredService<DiskStorageSettings>(), GC.GetGCMemoryInfo().TotalAvailableMemoryBytes));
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
            bearer.RequireHttpsMetadata = !signIn.AllowHttp && !builder.Environment.IsDevelopment();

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

    private static void AddFreeHoldAccess(
        this IServiceCollection services, AccessOptions access, AdminOptions admins, SignInOptions signIn)
    {
        string[] subjects = [.. admins.Subjects.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())];
        string[] emails = [.. admins.Emails.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim())];

        // Nobody could ever be approved. There is no default admin to fall back on.
        if (access.RequireApproval && subjects.Length == 0 && emails.Length == 0)
        {
            throw new InvalidOperationException(
                "No admin is named. Set Admin__Emails__0 or Admin__Subjects__0 to the person who runs the server, or "
                + "Access__RequireApproval=false to let anyone who can sign in use it.");
        }

        services.AddSingleton(new AccessSettings(subjects, emails, access.RequireApproval));
        services.AddSingleton(new RemovedRetention(TimeSpan.FromDays(access.RemovedRetentionDays)));
        services.AddSingleton(new AdminSignInDetails(
            signIn.Authority,
            string.IsNullOrWhiteSpace(admins.ClientId) ? signIn.ClientId : admins.ClientId));
        services.AddSingleton(new ServerVersion(
            typeof(FreeHoldSetupExtensions).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
            ?? "unknown"));
        services.AddScoped<IAccessManager, AccessManager>();
        services.AddScoped<IAdminManager, AdminManager>();
    }

    private static void AddFreeHoldWeb(this IServiceCollection services, WebOptions web) =>
        services.AddSingleton(provider =>
        {
            var admin = provider.GetRequiredService<AdminSignInDetails>();
            return new WebSignInDetails(
                admin.Authority, string.IsNullOrWhiteSpace(web.ClientId) ? admin.ClientId : web.ClientId);
        });

    // The web app holds no data. It signs in from the browser and asks the API, which checks every request.
    private static void UsePages(this WebApplication app)
    {
        var authority = app.Services.GetRequiredService<AdminSignInDetails>().Authority;
        var bearer = app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path == "/" && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
            {
                // Relative, so that it holds behind a proxy under whatever name the server is reached.
                context.Response.Redirect("app/");
                return;
            }

            // The Admin page is part of the web app. Its old address stays, as sign-in providers return to it; the query
            // carries their answer. Relative, so without a slash at the end it starts one level higher.
            if ((path == "/admin" || path == "/admin/")
                && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
            {
                var up = path == "/admin/" ? "../" : string.Empty;
                context.Response.Redirect($"{up}app/{context.Request.QueryString}#admin");
                return;
            }

            if (path.StartsWithSegments("/app"))
            {
                var sources = await ProviderOriginsAsync(authority, bearer, context.RequestAborted);
                var headers = context.Response.Headers;
                headers.ContentSecurityPolicy = ContentPolicy(path, sources);
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                headers.CacheControl = "no-cache";
            }

            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
    }

    private static string ContentPolicy(PathString path, string providerSources)
    {
        // The web app's HEIC decoder runs in a worker of its own, and only it may compile WebAssembly.
        if (path == "/app/heic-worker.js")
        {
            return "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; connect-src 'self'";
        }

        // Pictures and videos are decrypted in the browser, so they are shown from addresses the page makes.
        return $"default-src 'self'; connect-src 'self' {providerSources}; img-src 'self' blob: data:; "
            + "media-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'";
    }

    // The page reads the provider's description at the issuer, then asks for tokens wherever that says, which for
    // some providers is another host.
    private static async Task<string> ProviderOriginsAsync(
        string authority, JwtBearerOptions bearer, CancellationToken cancellationToken)
    {
        var origins = new List<string> { Origin(authority) };
        try
        {
            if (bearer.ConfigurationManager is { } manager
                && (await manager.GetConfigurationAsync(cancellationToken)).TokenEndpoint is { Length: > 0 } token
                && !origins.Contains(Origin(token)))
            {
                origins.Add(Origin(token));
            }
        }
        catch (InvalidOperationException)
        {
            // The provider cannot be reached now. The page could not sign in either.
        }

        return string.Join(' ', origins);

        static string Origin(string address) => new Uri(address).GetLeftPart(UriPartial.Authority);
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
        services.AddSingleton<IRecordContentAccessor, DiskRecordContentAccessor>();
        services.AddSingleton<IPreviousCopyAccessor, DiskPreviousCopyAccessor>();
        services.AddSingleton<IFolderAccessor, DiskFolderAccessor>();
    }

    // The server uses the database, and updates the tables of an existing one. Creating them is done separately,
    // except for SQLite (see docs/STANDARDS.md).
    private static void AddFreeHoldDatabase(this IServiceCollection services, DatabaseOptions database)
    {
        services.AddSingleton(_ => DatabaseUpdateScripts.Read(database.Provider));

        // An account of its own for updates, if one is set. An empty setting counts as none.
        var updates = string.IsNullOrWhiteSpace(database.UpdatesConnectionString)
            ? database.ConnectionString
            : database.UpdatesConnectionString;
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
                services.AddSingleton<IRecordAccessor, SqliteRecordAccessor>();
                services.AddSingleton<IDatabaseUpdateAccessor>(provider => new SqliteDatabaseUpdateAccessor(
                    provider.GetRequiredService<DbDataSource>(),
                    CreateSqliteUpdateSource(database.ConnectionString),
                    new SqliteConnectionStringBuilder(database.ConnectionString).DataSource));
                break;
            case DatabaseProvider.PostgreSql:
                services.AddSingleton<DbDataSource>(_ => NpgsqlDataSource.Create(database.ConnectionString));
                services.AddSingleton<IUserAccessor, PostgresUserAccessor>();
                services.AddSingleton<IFileIndexAccessor, PostgresFileIndexAccessor>();
                services.AddSingleton<IRecordAccessor, PostgresRecordAccessor>();
                // Not pooled, so that the connection that may change tables is closed once the updates are made.
                services.AddSingleton<IDatabaseUpdateAccessor>(provider => new PostgresDatabaseUpdateAccessor(
                    provider.GetRequiredService<DbDataSource>(),
                    NpgsqlDataSource.Create(
                        new NpgsqlConnectionStringBuilder(updates) { Pooling = false, CommandTimeout = 0 })));
                break;
            case DatabaseProvider.SqlServer:
                services.AddSingleton(_ => SqlClientFactory.Instance.CreateDataSource(database.ConnectionString));
                services.AddSingleton<IUserAccessor, SqlServerUserAccessor>();
                services.AddSingleton<IFileIndexAccessor, SqlServerFileIndexAccessor>();
                services.AddSingleton<IRecordAccessor, SqlServerRecordAccessor>();
                services.AddSingleton<IDatabaseUpdateAccessor>(provider => new SqlServerDatabaseUpdateAccessor(
                    provider.GetRequiredService<DbDataSource>(),
                    SqlClientFactory.Instance.CreateDataSource(
                        new SqlConnectionStringBuilder(updates) { Pooling = false, CommandTimeout = 0 }
                            .ConnectionString)));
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

    // References are checked at the end of an update instead, so that a table can be built again. Nothing is pooled
    // and nothing times out.
    private static DbDataSource CreateSqliteUpdateSource(string connectionString) =>
        SqliteFactory.Instance.CreateDataSource(new SqliteConnectionStringBuilder(connectionString)
        {
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = false,
            Pooling = false,
            DefaultTimeout = 0,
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
