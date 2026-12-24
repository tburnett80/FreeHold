var builder = DistributedApplication.CreateBuilder(args);

var repository = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));

var keycloak = builder.AddContainer("keycloak", "quay.io/keycloak/keycloak", "26.8.4")
    .WithArgs("start-dev", "--import-realm")
    .WithBindMount(Path.Combine(repository, "dev", "keycloak"), "/opt/keycloak/data/import", isReadOnly: true)
    .WithHttpEndpoint(port: 8081, targetPort: 8080)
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
    .WithEnvironment(
        "ConnectionStrings__FreeHold",
        $"Host=localhost;Port=5433;Database=freehold;Username=freehold_server;Password={databasePassword}")
    .WithEnvironment("Authentication__Authority", "http://localhost:8081/realms/freehold")
    .WithEnvironment("Authentication__Audience", "freehold-api")
    .WithEnvironment("Storage__RootPath", Path.Combine(repository, ".data"))
    .WithHttpHealthCheck("/health")
    .WaitFor(keycloak)
    .WaitFor(database);

builder.Build().Run();
