### Base image and dependencies
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled as base
WORKDIR /app
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "FreeHold.Api.dll"]


### Build / SDK image that gets thrown away. 
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# src/ holds the solution, build config and projects, so one COPY is enough.
COPY src/ ./
RUN dotnet publish FreeHold.Api -c Release -o /app


### Final runtime image 
FROM base as final
COPY --from=build /app .
