using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using FreeHold.Core.Accessors;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace FreeHold.Tests.Api;

/// <summary>
/// The real server with test settings. Files go to a temporary folder and tokens are signed with a local key.
/// The database is mocked unless a connection string is given.
/// </summary>
internal sealed class TestServer : WebApplicationFactory<Program>
{
    public const string Issuer = "https://issuer.test/realms/freehold";
    public const string Audience = "freehold-api";
    public const string ClientId = "freehold-app";

    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test" };

    private readonly Dictionary<string, string> _settings = [];

    public string StorageRoot { get; } = Directory.CreateTempSubdirectory("freehold-test-").FullName;

    private readonly string _databaseFolder = Directory.CreateTempSubdirectory("freehold-test-db-").FullName;

    /// <summary>A SQLite database of this server's own, apart from the folder its files go to.</summary>
    public string SqliteConnection => $"Data Source={Path.Combine(_databaseFolder, "freehold.db")}";

    public string Environment { get; init; } = "Production";

    /// <summary>Set to use a real identity provider instead of the local signing key.</summary>
    public string? Authority { get; init; }

    public Mock<IUserAccessor> Users { get; } = new();

    public Mock<IFileIndexAccessor> Index { get; } = new();

    public Mock<IDatabaseUpdateAccessor> DatabaseUpdates { get; } = new();

    public TestServer()
    {
        // What the server asks of the database as it starts.
        DatabaseUpdates.Setup(d => d.FindVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
        Index.Setup(i => i.ListErasedAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Users.Setup(u => u.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    /// <summary>Set to use the real database accessors. Nothing connects until they are used.</summary>
    public string? DatabaseConnection { get; init; }

    /// <summary>Set to leave the connection string out, as someone relying on its default would.</summary>
    public bool NoConnectionString { get; init; }

    /// <summary>Set to change the registrations further, after the ones below.</summary>
    public Action<IServiceCollection>? Registrations { get; set; }

    public TestServer With(string setting, string value)
    {
        _settings[setting] = value;
        return this;
    }

    public HttpClient CreateClient(string? token)
    {
        var client = CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    public static string CreateToken(
        string? subject = "subject-1",
        string issuer = Issuer,
        string audience = Audience,
        bool expired = false,
        SecurityKey? key = null,
        string? email = null,
        bool emailVerified = true,
        string? name = null)
    {
        var year = expired ? 2001 : 2100;
        var claims = new Dictionary<string, object>();
        if (subject is not null)
        {
            claims["sub"] = subject;
        }

        if (email is not null)
        {
            claims["email"] = email;
            claims["email_verified"] = emailVerified;
        }

        if (name is not null)
        {
            claims["name"] = name;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            NotBefore = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            IssuedAt = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Expires = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.UseSetting("Authentication:Authority", Authority ?? Issuer);
        builder.UseSetting("Authentication:Audience", Audience);
        builder.UseSetting("Authentication:ClientId", ClientId);
        if (!NoConnectionString)
        {
            builder.UseSetting("ConnectionStrings:FreeHold", DatabaseConnection ?? SqliteConnection);
        }

        builder.UseSetting("Storage:RootPath", StorageRoot);
        builder.UseSetting("Storage:MinFreeBytes", 0.ToString(CultureInfo.InvariantCulture));

        // Open, so that tests of other things need no admin. Tests of approval turn it on.
        builder.UseSetting("Access:RequireApproval", "false");
        foreach (var (setting, value) in _settings)
        {
            builder.UseSetting(setting, value);
        }

        builder.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });

        builder.ConfigureTestServices(services =>
        {
            // The database is shared between tests and each has its own storage, so no server may work on accounts
            // unasked. Tests run IEncryptionManager.ProcessPendingAsync themselves.
            services.Remove(services.Single(s => s.ImplementationType?.Name == "EncryptionWorker"));

            if (DatabaseConnection is null)
            {
                services.Replace(ServiceDescriptor.Singleton(Users.Object));
                services.Replace(ServiceDescriptor.Singleton(Index.Object));
                services.Replace(ServiceDescriptor.Singleton(DatabaseUpdates.Object));
            }

            if (Authority is null)
            {
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    var provider = new OpenIdConnectConfiguration { Issuer = Issuer };
                    provider.SigningKeys.Add(SigningKey);
                    options.Configuration = provider;
                });
            }

            Registrations?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(StorageRoot))
        {
            Directory.Delete(StorageRoot, recursive: true);
        }

        if (disposing && Directory.Exists(_databaseFolder))
        {
            Directory.Delete(_databaseFolder, recursive: true);
        }
    }
}
