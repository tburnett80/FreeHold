# Standards

Design, build and testing rules for the FreeHold server: a .NET process, run in Docker, that backs up data from mobile clients.

The mobile clients live in separate repositories.

The web app at `/app/`, where users see their own data and admins run the server, is in `FreeHold.Web/`: TypeScript and Svelte 5 (runes only), built by Vite in the Docker build and served from `wwwroot/app/`. It has the server's layers: screens call Managers, Managers call Engines and Accessors, each behind an interface, and only `setup.ts` names the concrete classes. It loads no outside resource, only ever sets text as text, and has light and dark themes. Its Admin page calls the admin API, which checks every request.

## Principles

- **Data sovereignty.** User data stays on the user's server. No third-party services, telemetry or cloud dependencies without an explicit decision.
- **Never lose data.** When correctness and speed conflict, choose correctness.
- **User content is opaque to the server.** It never inspects content, and cannot read it when the user has encryption on.
- **Keep it small.** Prefer the framework over a new package. Ask before adding a dependency.

## .NET

- Target .NET 10 (LTS). Pin the SDK in `global.json`.
- Enable `Nullable`, `ImplicitUsings` and `TreatWarningsAsErrors` in `Directory.Build.props`.
- Manage package versions centrally in `Directory.Packages.props`.
- I/O is async end to end and passes the `CancellationToken` through. No `.Result` or `.Wait()`.
- Stream file content. Never buffer a whole upload or download in memory.
- Register services with dependency injection; bind configuration to validated options classes.
- A package with a known vulnerability fails the build. Raise it to a patched version; do not silence the warning.
- Log with `ILogger` and message templates, to stdout. No PII, tokens or keys in logs, and nothing a user stores, file and folder names included. Ids of users, files and records may be logged. Errors are written without their message, by every logger.

## Telemetry

- Off unless `Telemetry__Enabled` is true, and then no OpenTelemetry provider or exporter is registered.
- Only what `FreeHold.ServiceDefaults/Telemetry/TelemetryAllowList.cs` names is sent. Before adding a field or a message placeholder, check that its values are numbers, one of a fixed set, a route template or an id, and add it to the collector's list in the hub (`run/collector.yaml`) too.
- A user's id goes on traces and log messages, never on a metric.
- FreeHold's own signals are in `FreeHold.Core/Telemetry/`. Accessors carry none: `AccessorProxy` stands in front of them while telemetry is on.
- `TelemetryTests` sends marker values through the server and fails if one of them, or an unlisted field, comes out. Extend it with new signals.

## Layout

```
src/        solution (FreeHold.slnx), global.json, Directory.*.props and the projects
src/tests/  one test project; tiers are separated by category (see TESTING.md)
```

- Scripts are Bash (`scripts/`), not .NET programs. `dotnet` is for the application and its tests.

## Data

- Metadata (users, devices, file index) lives in a database behind a vendor-neutral Accessor contract (see `ARCHITECTURE.md`). SQLite is the default; PostgreSQL and SQL Server are also supported. The same integration tests run on each.
- Accessors use ADO.NET and map rows to DTOs themselves. No ORM.
- The server creates a database only for SQLite, which has no database server to set up: when the file is missing, startup creates it from `src/FreeHold.Api/Setup/sqlite-schema.sql`. For the other databases, `../database/` holds the shared schema and data scripts, and an image per database that applies them. Change a script together with the SQL that depends on it, and keep the SQLite script and the shared one the same.
- The server changes the tables of an existing database only with the numbered scripts in `src/FreeHold.Api/Setup/Updates/`, applied at start. Every change to the tables needs one; see its `README.md`. An upgrade must not lose data.
- Use standard (ANSI) SQL in scripts and Accessors, even where a vendor feature is shorter or faster. Each database still has its own Accessor classes (see `ARCHITECTURE.md`), which use vendor SQL only where the standard has no answer, such as locking a row.
- The server's database account can read and add rows, change what is set about an account and the limits, change contacts and calendar entries, and mark a file as deleted or erased, or restore it. It cannot delete rows or change tables. Updates to the tables use an account of their own, only while the server starts. SQLite has no accounts, so there this is not enforced.
- File content lives in a mounted volume, not in the database.
- Each contact and calendar entry is stored as a file of its own, never in the photo folders; the database holds only what syncing it needs.

## Security

### Authentication

- Clients authenticate with an external OpenID Connect provider. The server validates tokens and never stores passwords.
- Use standard OIDC only, so any compliant provider works. No provider-specific code.
- Every endpoint requires a valid token, except health, the web app's files, and `GET /api/v1/connection`, `GET /api/v1/admin/sign-in` and `GET /api/v1/web/sign-in`, which say where to sign in.
- A new user waits for an admin's approval unless `Access__RequireApproval` is false. Admins are named in the settings, by subject or verified email address; there is no default admin.
- Users can reach only their own data.
- A user is identified by the token's issuer and subject together.

### Encryption

- Encryption is the user's choice (see `REQUIREMENTS.md`). Clients do all decryption, and all encryption except when it is turned on for data the server already holds (`ENCRYPTION_API.md`). No private key ever reaches the server.
- The server never receives private keys.
- Each file or record is encrypted with its own random key, and that key is encrypted with the user's public key.
- Metadata records which public key each item is encrypted to.
- All clients use the `age` format. Before the first mobile release, a trial must show that a large video encrypted on one platform decrypts on the other, with acceptable speed and memory use.
- No server feature may depend on reading file content (thumbnails, search, content inspection).
- Checksums are computed over the bytes the client sends, encrypted or not.
- With encryption on, the client also encrypts file names and other sensitive metadata.

### Transport

- A reverse proxy terminates HTTPS. The container serves HTTP and must not be exposed directly to the internet.
- Accept forwarded headers only from configured, trusted proxies.

## Local development

- Start the server with Aspire (`src/FreeHold.AppHost`).
- Add a container there with the first code that uses it, not before.
- Aspire turns telemetry on and sends it to its local dashboard.
- Aspire starts Keycloak with the test realm in `dev/keycloak/`, and PostgreSQL from the image `freehold-postgres:local`. The database's data stays in the volume `freehold-dev-database`; remove that volume after changing the tables.
- To connect a phone on the same network, set `FREEHOLD_LAN_ADDRESS` to this computer's IPv4 address when starting Aspire. The API (port 5191) and Keycloak (port 8081) then listen on that address instead of `localhost`, over plain HTTP, so use it only on a network you trust. A user who signs in at a different address counts as a different user, because the token's issuer changes.
- The API description is at `/openapi/v1.json`, in development only.
- Aspire's dashboard telemetry is turned off in its launch settings.

## Docker

- Multi-stage build: SDK image to build, chiseled ASP.NET runtime image to run. It must be the `extra` variant, because the SQL Server driver needs its language data.
- Run as a non-root user.
- Configure through environment variables (see `README.md`). The server does not start when a required one is missing. No secrets in the image or the repository.
- All persistent data goes in mounted volumes. Replacing the container must lose nothing.
- Expose an HTTP health endpoint. The image has no shell or `curl`, so checks come from outside the container.
- The server only names the images it needs. It never builds them, in code, tests, scripts or Aspire. As in a deployment, they are expected to be available.
- `docker build` must work from a clean checkout with no local setup.

## Testing

See `TESTING.md`.

## Definition of done

- `dotnet build` passes with no warnings.
- `./scripts/test.sh` passes, with no tests skipped to get there.
- Line coverage on new and changed lines is at or above 80%.
- `docker build` succeeds when the change affects the build or runtime.
- Docs affected by the change are updated.
