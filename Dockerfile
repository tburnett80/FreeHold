### Base image and dependencies
# "extra" adds the language data (ICU) that the SQL Server driver needs.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra as base
WORKDIR /app
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "FreeHold.Api.dll"]


### The web app, which the server serves at /app/. Built files are the same for every platform.
FROM --platform=$BUILDPLATFORM node:24-alpine AS web
WORKDIR /web
COPY src/FreeHold.Web/package.json src/FreeHold.Web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/FreeHold.Web/ ./
# FreeHold's licence goes into the app's notices. vite.config.ts looks for it two folders up.
COPY LICENSE /LICENSE
# The web app links to the source of this version. Set SOURCE_URL when building a changed FreeHold.
ARG VERSION=0.0.0
ARG SOURCE_URL
RUN npm run build


### Build / SDK image that gets thrown away. 
# The build always runs on the machine's own platform. Its output is portable, so multi-platform builds need no emulation.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# src/ holds the solution, build config and projects, so one COPY is enough.
COPY src/ ./
COPY --from=web /web/dist FreeHold.Api/wwwroot/app/
# Published beside the server. The project looks for it two folders up.
COPY LICENSE /LICENSE
# Stamped into the server's assemblies. CI passes the release number.
ARG VERSION=0.0.0-local
RUN dotnet publish FreeHold.Api -c Release -o /app -p:UseAppHost=false -p:Version="$VERSION"
# SqlClient's native part for Windows is under Microsoft's own terms, which the AGPL does not allow. It cannot run in
# this image, so it is left out.
RUN rm /app/runtimes/win-*/native/Microsoft.Data.SqlClient.SNI.dll
RUN mkdir /data


### Final runtime image 
FROM base as final
LABEL org.opencontainers.image.licenses="AGPL-3.0-only"
COPY --from=build /app .

# File content. Mount a volume here so replacing the container loses nothing.
COPY --from=build --chown=$APP_UID /data /data
ENV Storage__RootPath=/data
VOLUME /data
