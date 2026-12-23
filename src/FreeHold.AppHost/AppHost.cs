var builder = DistributedApplication.CreateBuilder(args);

builder.AddDotnetProject("api", "../FreeHold.Api/FreeHold.Api.csproj")
    .WithHttpHealthCheck("/health");

builder.Build().Run();
