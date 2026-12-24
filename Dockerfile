### Base image and dependencies
# "extra" adds the language data (ICU) that the SQL Server driver needs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra as base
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
RUN mkdir /data


### Final runtime image 
FROM base as final
COPY --from=build /app .

# File content. Mount a volume here so replacing the container loses nothing.
COPY --from=build --chown=$APP_UID /data /data
ENV Storage__RootPath=/data
VOLUME /data
