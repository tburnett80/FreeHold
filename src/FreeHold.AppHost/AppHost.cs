using System.Net;
using System.Net.Sockets;

var builder = DistributedApplication.CreateBuilder(args);

var repository = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));

// Set FREEHOLD_LAN_ADDRESS to this computer's IPv4 address to let a phone on the same network connect. The API and
// Keycloak then listen on that address instead of localhost. See docs/STANDARDS.md.
const string lanVariable = "FREEHOLD_LAN_ADDRESS";
var host = Environment.GetEnvironmentVariable(lanVariable) is { Length: > 0 } lanAddress
    ? ParseLanAddress(lanAddress)
    : "localhost";

var keycloak = builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.8.4")
    .WithArgs("start-dev", "--import-realm")
    // The realm allows the admin page to sign in at this address as well as at localhost.
    .WithEnvironment("FREEHOLD_HOST", host)
    .WithBindMount(Path.Combine(repository, "dev", "keycloak"), "/opt/keycloak/data/import", isReadOnly: true)
    .WithHttpEndpoint(port: 8081, targetPort: 8080)
    .WithEndpoint("http", endpoint => endpoint.TargetHost = host)
    .WithHttpHealthCheck("/realms/freehold");

// The image must already exist here; it is built by the database project, never by this one. Its tables are only
// created in a new volume, so after changing them, remove the volume: docker volume rm freehold-dev-database
const string databasePassword = "local-dev-only";
var database = builder.AddContainer("database", "freehold-postgres", "local")
    .WithImagePullPolicy(ImagePullPolicy.Never)
    .WithEnvironment("POSTGRES_PASSWORD", databasePassword)
    .WithEnvironment("FREEHOLD_SERVER_PASSWORD", databasePassword)
    .WithVolume("freehold-dev-database", "/var/lib/postgresql")
    .WithEndpoint(port: 5433, targetPort: 5432, name: "sql");

builder.AddDotnetProject("api", "../FreeHold.Api/FreeHold.Api.csproj")
    .WithEndpoint("http", endpoint => endpoint.TargetHost = host)
    // Sent to Aspire's own dashboard, on this computer.
    .WithEnvironment("Telemetry__Enabled", "true")
    .WithEnvironment("Database__Provider", "PostgreSql")
    .WithEnvironment(
        "ConnectionStrings__FreeHold",
        $"Host=localhost;Port=5433;Database=freehold;Username=freehold_server;Password={databasePassword}")
    // Must be the address clients sign in at: Keycloak names it as the issuer of their tokens.
    .WithEnvironment("Authentication__Authority", $"http://{host}:8081/realms/freehold")
    .WithEnvironment("Authentication__Audience", "freehold-api")
    .WithEnvironment("Authentication__ClientId", "freehold-app")
    // The dev realm's admin, who approves everyone else at /admin/.
    .WithEnvironment("Admin__Emails__0", "test-admin@example.test")
    .WithEnvironment("Admin__ClientId", "freehold-admin")
    .WithEnvironment("Storage__RootPath", Path.Combine(repository, ".data"))
    .WithHttpHealthCheck("/health")
    .WaitFor(keycloak)
    .WaitFor(database);

builder.Build().Run();

// A wildcard such as 0.0.0.0 is refused because it cannot be used as the sign-in address.
static string ParseLanAddress(string value) =>
    IPAddress.TryParse(value, out var address)
        && address.AddressFamily == AddressFamily.InterNetwork
        && !address.Equals(IPAddress.Any)
        ? address.ToString()
        : throw new InvalidOperationException(
            $"{lanVariable} must be this computer's IPv4 address, such as 192.168.1.20, but was '{value}'.");
