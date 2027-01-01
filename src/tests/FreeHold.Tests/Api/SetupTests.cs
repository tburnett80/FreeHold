using System.Data.Common;
using System.Net;
using System.Text.Json;
using FreeHold.Core.Accessors;
using FreeHold.Core.Accessors.Postgres;
using FreeHold.Core.Accessors.Sqlite;
using FreeHold.Core.Accessors.SqlServer;
using FreeHold.Core.Managers;
using FreeHold.Api.Setup;
using FreeHold.Tests.Accessors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;

namespace FreeHold.Tests.Api;

[TestClass]
[TestCategory("Integration")]
public sealed class SetupTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    [DataRow(null, typeof(SqliteUserAccessor), typeof(SqliteFileIndexAccessor), typeof(SqliteConnection))]
    [DataRow("Sqlite", typeof(SqliteUserAccessor), typeof(SqliteFileIndexAccessor), typeof(SqliteConnection))]
    [DataRow("PostgreSql", typeof(PostgresUserAccessor), typeof(PostgresFileIndexAccessor), typeof(NpgsqlConnection))]
    [DataRow("SqlServer", typeof(SqlServerUserAccessor), typeof(SqlServerFileIndexAccessor), typeof(SqlConnection))]
    public void Services_ByDatabaseProvider_UseThatDatabasesClasses(
        string? provider, Type users, Type index, Type connectionType)
    {
        // Each driver accepts its own words in a connection string.
        var connectionString = provider switch
        {
            "PostgreSql" => "Host=database.invalid",
            "SqlServer" => "Server=database.invalid",
            _ => null,
        };
        using var server = new TestServer { DatabaseConnection = connectionString ?? "" };
        if (connectionString is null)
        {
            server.With("ConnectionStrings:FreeHold", server.SqliteConnection);
        }
        if (provider is not null)
        {
            server.With("Database:Provider", provider);
        }

        using var scope = server.Services.CreateScope();

        Assert.IsInstanceOfType<FileManager>(scope.ServiceProvider.GetRequiredService<IFileManager>());
        Assert.IsInstanceOfType(scope.ServiceProvider.GetRequiredService<IUserAccessor>(), users);
        Assert.IsInstanceOfType(scope.ServiceProvider.GetRequiredService<IFileIndexAccessor>(), index);
        using var connection = scope.ServiceProvider.GetRequiredService<DbDataSource>().CreateConnection();
        Assert.IsInstanceOfType(connection, connectionType);
    }

    [TestMethod]
    public async Task Startup_DatabaseCannotBeReached_StillAnswers()
    {
        using var server = new TestServer();
        var looked = new TaskCompletionSource();
        server.DatabaseUpdates.Setup(d => d.FindVersionAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DataStoreException("No database.", new TimeoutException()));
        server.Index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>()))
            .Callback(() => looked.SetResult())
            .ThrowsAsync(new DataStoreException("No database.", new TimeoutException()));
        using var client = server.CreateClient();

        await looked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        using var response = await client.GetAsync("/health", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public void Startup_TablesFromAnEarlierVersion_StopsWithAnExplanation()
    {
        using var server = new TestServer();
        server.DatabaseUpdates.Setup(d => d.FindVersionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((int?)null);
        server.DatabaseUpdates.Setup(d => d.HasFirstTablesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => server.CreateClient());

        Assert.Contains("earlier version", failure.Message);
    }

    [TestMethod]
    public async Task Startup_SqliteDatabaseOfNumber1_IsUpdatedBeforeItAnswers()
    {
        using var server = new TestServer
        {
            DatabaseConnection = "",
            Registrations = services => services.AddSingleton(
                DatabaseUpdateScripts.Read(typeof(SetupTests).Assembly, "fixtures/Updates/Sqlite/")),
        };
        server.With("ConnectionStrings:FreeHold", server.SqliteConnection);
        await FirstTables.CreateSqliteAsync(server.SqliteConnection, TestContext.CancellationToken);
        using var client = server.CreateClient();

        using var response = await client.GetAsync("/health", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var database = server.Services.GetRequiredService<IDatabaseUpdateAccessor>();
        Assert.AreEqual(3, await database.FindVersionAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow("PostgreSql", "Host=database.invalid", typeof(PostgresDatabaseUpdateAccessor))]
    [DataRow("SqlServer", "Server=database.invalid", typeof(SqlServerDatabaseUpdateAccessor))]
    public void Services_ByDatabaseProvider_UpdateThatDatabase(string provider, string connection, Type expected)
    {
        using var server = new TestServer { DatabaseConnection = connection };
        server.With("Database:Provider", provider).With("ConnectionStrings:FreeHoldUpdates", connection);
        // Nothing is there to connect to.
        server.Registrations = services => services.Remove(
            services.Single(s => s.ImplementationType?.Name == "DatabaseUpdateStartup"));

        Assert.IsInstanceOfType(server.Services.GetRequiredService<IDatabaseUpdateAccessor>(), expected);
    }

    [TestMethod]
    public async Task Startup_AnHourLater_CleansTheBinAgain()
    {
        using var server = new TestServer();
        var cleanups = new SemaphoreSlim(0);
        server.Index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>()))
            .Callback(() => cleanups.Release())
            .ReturnsAsync([]);
        var clock = new HourPassingClock();
        using var factory = server.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
        using var client = factory.CreateClient();

        Assert.IsTrue(await cleanups.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken));
        Assert.IsTrue(await cleanups.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken));
        Assert.AreEqual(TimeSpan.FromHours(1), clock.Waited);
    }

    /// <summary>A clock whose first timer goes off at once, as if its wait had passed.</summary>
    private sealed class HourPassingClock : TimeProvider
    {
        public TimeSpan Waited { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != TimeSpan.FromHours(1))
            {
                return base.CreateTimer(callback, state, dueTime, period);
            }

            Waited = period;
            return base.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    [TestMethod]
    public void Connections_ToSqlite_CheckReferencesAndNeverCreateTheFileThemselves()
    {
        using var server = new TestServer { DatabaseConnection = "" };
        server.With("ConnectionStrings:FreeHold", server.SqliteConnection);

        using var connection = server.Services.GetRequiredService<DbDataSource>().CreateConnection();

        var settings = new SqliteConnectionStringBuilder(connection.ConnectionString);
        Assert.AreEqual(SqliteOpenMode.ReadWrite, settings.Mode);
        Assert.IsTrue(settings.ForeignKeys);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("Sqlite")]
    public void Start_SqliteWithoutAConnectionString_CreatesTheDatabaseBesideTheFiles(string? provider)
    {
        using var server = new TestServer { NoConnectionString = true };
        if (provider is not null)
        {
            server.With("Database:Provider", provider);
        }

        using var client = server.CreateClient();

        Assert.IsTrue(File.Exists(Path.Combine(server.StorageRoot, "freehold.db")));
    }

    [TestMethod]
    [DataRow("PostgreSql")]
    [DataRow("SqlServer")]
    public void Start_OtherDatabaseWithoutAConnectionString_Fails(string provider)
    {
        using var server = new TestServer { NoConnectionString = true }.With("Database:Provider", provider);

        var failure = Assert.ThrowsExactly<OptionsValidationException>(() => server.CreateClient());

        Assert.Contains("ConnectionStrings:FreeHold is not set.", failure.Message);
    }

    [TestMethod]
    [DataRow("Oracle")]
    [DataRow("99")]
    public void Start_UnknownDatabaseProvider_Fails(string provider)
    {
        using var server = new TestServer().With("Database:Provider", provider);

        Assert.ThrowsExactly<InvalidOperationException>(() => server.CreateClient());
    }

    [TestMethod]
    [DataRow(null, true)]
    [DataRow("true", false)]
    public void SignIn_OverPlainHttp_OnlyWhereAllowed(string? allowed, bool requiresHttps)
    {
        using var server = new TestServer();
        if (allowed is not null)
        {
            server.With("Authentication:AllowHttp", allowed);
        }

        var options = server.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.AreEqual(requiresHttps, options.RequireHttpsMetadata);
    }

    [TestMethod]
    public void Limits_NotConfigured_AreOnByDefault()
    {
        using var server = new TestServer();

        var limits = server.Services.GetRequiredService<UploadLimits>();

        Assert.AreEqual(new UploadLimits(1_073_741_824, 10_737_418_240), limits);
    }

    [TestMethod]
    [DataRow("Authentication:Authority", "")]
    [DataRow("Authentication:Authority", "not an address")]
    [DataRow("Authentication:Audience", "")]
    [DataRow("Authentication:ClientId", "")]
    [DataRow("ConnectionStrings:FreeHold", "")]
    [DataRow("Storage:RootPath", "")]
    [DataRow("Storage:MaxFileBytes", "0")]
    [DataRow("Storage:MaxUserBytes", "-1")]
    public void Start_InvalidSetting_Fails(string setting, string value)
    {
        using var server = new TestServer().With(setting, value);

        Assert.ThrowsExactly<OptionsValidationException>(() => server.CreateClient());
    }

    [TestMethod]
    [DataRow("Production")]
    [DataRow("Development")]
    public void Endpoints_ExceptHealthConnectionAndDescription_RequireSignIn(string environment)
    {
        using var server = new TestServer { Environment = environment };

        var open = server.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Where(e => e.Metadata.GetMetadata<IAuthorizeData>() is null
                || e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => ((RouteEndpoint)e).RoutePattern.RawText)
            .Order();

        string[] expected = environment == "Development"
            ? ["/alive", "/health", "/openapi/{documentName}.json", "api/v1/admin/sign-in", "api/v1/connection", "api/v1/web/sign-in"]
            : ["/health", "api/v1/admin/sign-in", "api/v1/connection", "api/v1/web/sign-in"];
        Assert.AreSequenceEqual(expected, open);
    }

    [TestMethod]
    public async Task OpenApi_InDevelopment_DescribesUploadAndSignIn()
    {
        using var server = new TestServer { Environment = "Development" };
        using var client = server.CreateClient();

        using var document = JsonDocument.Parse(
            await client.GetStringAsync("/openapi/v1.json", TestContext.CancellationToken));

        var upload = document.RootElement.GetProperty("paths").GetProperty("/api/v1/files/{id}").GetProperty("put");
        Assert.AreEqual(
            "binary",
            upload.GetProperty("requestBody").GetProperty("content").GetProperty("application/octet-stream")
                .GetProperty("schema").GetProperty("format").GetString());
        Assert.AreSequenceEqual(
            new[]
            {
                "Content-Digest", "Content-Disposition", "FreeHold-Content-Tag", "FreeHold-Edit-Of", "FreeHold-Folder",
                "FreeHold-Group", "FreeHold-Info", "FreeHold-Key", "FreeHold-Taken-At", "id", "Upload-Length",
                "Upload-Offset",
            },
            upload.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Order());
        Assert.AreEqual("Bearer", document.RootElement.GetProperty("security")[0].EnumerateObject().Single().Name);
    }

    [TestMethod]
    public async Task OpenApi_Connection_NeedsNoSignIn()
    {
        using var server = new TestServer { Environment = "Development" };
        using var client = server.CreateClient();

        using var document = JsonDocument.Parse(
            await client.GetStringAsync("/openapi/v1.json", TestContext.CancellationToken));

        var get = document.RootElement.GetProperty("paths").GetProperty("/api/v1/connection").GetProperty("get");
        Assert.AreEqual(0, get.GetProperty("security").GetArrayLength());
    }

    [TestMethod]
    public async Task OpenApi_InProduction_IsNotServed()
    {
        using var server = new TestServer();
        using var client = server.CreateClient();

        using var response = await client.GetAsync("/openapi/v1.json", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
