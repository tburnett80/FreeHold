# FreeHold
Server process for FreeHold mobile sync to enable private cloud like backup with full data sovereignty. 

## Image

Each change to `main` publishes `ghcr.io/tburnett80/freehold` for x64 and 64-bit ARM, as `:latest` and by its version, such as `:0.1.2`, and tags that commit `v0.1.2` in git. There is no database image: you choose the database.

The version is also built into the server and is on the image's `org.opencontainers.image.version` label. It comes from the commit subjects since the last tag, so write them as one-line Conventional Commits (`feat: ...`, `fix: ...`, `feat!: ...` for a breaking change). Before 1.0, a breaking change raises the middle number and anything else the last one. Afterwards a breaking change raises the first, `feat` the middle and anything else the last. A tag pushed by hand, such as `v1.0.0`, publishes that number.

## Web app

Open `https://<your server>/app/` to view, download, delete and recover your files, and to view your contacts and calendar entries. On an encrypted account, choose your key backup file; the key stays in your browser. Your provider must allow `https://<your server>/app/` as a redirect address for the client named by `Web__ClientId`.

## Administration

Open `https://<your server>/admin/` (the web app's Admin page) and sign in as a named admin to approve people, set limits, remove users and see storage use. Your provider needs a public client that uses PKCE, allows that redirect address and your server's origin, and issues tokens for `Authentication__Audience`.

## Encryption

Each user chooses whether their data is encrypted. Their device holds the private key; the server only ever has the public one, and cannot recover data whose key is lost. No outside expert has audited this encryption.

A user can get their files back without the server or its database, from a copy of the storage folder and their private key, with [age](https://age-encryption.org) and `jq` installed:

```bash
scripts/rebuild-encrypted.sh key.txt /path/to/storage 1 rebuilt
```

The number is the user's folder under `library/`. The script cannot tell items in Recently deleted from live ones.

## Licenses

FreeHold is under the [GNU Affero General Public License, version 3](LICENSE). See also [the third-party notices](src/THIRD-PARTY-NOTICES.txt), which are also published with the server.

The container image also holds software from its base, [`mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra`](https://github.com/dotnet/dotnet-docker), which is .NET on Ubuntu, each part under its own licence. The copyright files are inside the image, in `/usr/share/dotnet` and `/usr/share/doc`, and [Ubuntu publishes the source of its packages](https://launchpad.net/ubuntu).

## Memory

The server runs in 512 MB. With less than it needs for many large contacts at once, requests wait their turn.

## Telemetry

Off by default, and then none of it is set up. To watch your server, run an [OpenTelemetry collector](https://opentelemetry.io/docs/collector/) of your own, and set `Telemetry__Enabled=true` and `OTEL_EXPORTER_OTLP_ENDPOINT` to its address. Nothing is ever sent to us or to anyone you did not name. With it on and no address, the server does not start.

It sends:

- Request times and failures, by route.
- Uploads by outcome, their bytes and how long they took.
- Sign-ins refused, by reason, and users turned away.
- Database call times and failures, by operation and error code.
- Disk space left, disk failures, and whether the database answers.
- Background work: when it last worked, how long it took, and what failed.
- The .NET runtime's metrics, and the server's own log messages and errors.

Traces and log messages carry FreeHold's id for the user, and ids of files, so that a problem can be followed. Nothing you store is sent, and no name, email address, IP address, token, path or file name. Errors, also in the console and with telemetry off, are written without their message, which could quote such things.

## Upgrading

A new version updates the database's tables by itself when it starts, from any version since 0.4.0. Back up first. Each update is made whole or not at all, and the server does not start if one fails: its log says why. With SQLite, the database is first copied to `freehold.db.before-<number>.bak` beside it.

PostgreSQL and SQL Server need an account that may change the tables, apart from the limited one the server works with: set `ConnectionStrings__FreeHoldUpdates`. The server uses it only for updates and closes it before serving anyone.

To go back to an earlier version after the tables were updated, restore the copy or backup made before, then run the `UPDATE` under Backups. Version 0.5.4 and earlier cannot tell that a database is newer than they are, so do not start one on updated tables.

## Backups

Back up the database and the storage folder together, and restore both from the same backup. Neither is enough alone: without the files the database lists what it cannot give, and without the database the files are not listed.

After restoring them, run this once with the database's owner account (the file itself for SQLite), with a value you have not used before, so that the apps load their lists afresh. For contacts and calendar entries they also send back what the backup lacks:

```sql
UPDATE users SET list_id = 'restored-2026-01-31';
```

## Settings

Set these as environment variables on the container.

| Variable | Meaning | Default |
|---|---|---|
| `Authentication__Authority` | Address of your OpenID Connect provider (HTTPS) | required |
| `Authentication__Audience` | Audience that access tokens must be issued for | required |
| `Authentication__AllowHttp` | Accept a provider over plain HTTP, such as on a home network with no certificate. Sign-in tokens then cross that network unprotected | `false` |
| `Authentication__ClientId` | Client that the mobile apps sign in as at your provider. The server tells it to them | required |
| `ConnectionStrings__FreeHold` | Database connection string. For SQLite, the database file, as `Data Source=` and a full path | SQLite: `freehold.db` in `Storage__RootPath` (`/data/freehold.db`). Others: required |
| `ConnectionStrings__FreeHoldUpdates` | Account that may change the tables, used only to update them at start. Not used by SQLite | `ConnectionStrings__FreeHold` |
| `Database__Provider` | `Sqlite`, `PostgreSql` or `SqlServer` | `Sqlite` |
| `Admin__Emails__0`, `Admin__Subjects__0` | Who runs the server, by verified email address or by subject at the provider. Add `__1` and so on for more | at least one, unless approval is off |
| `Admin__ClientId` | Client that the web app signs in as from its Admin page. Its redirect address is `https://<your server>/admin/` | `Authentication__ClientId` |
| `Web__ClientId` | Client that the web app signs in as. Its redirect address is `https://<your server>/app/` | `Admin__ClientId` |
| `Access__RequireApproval` | New users wait for an admin. `false` lets anyone who can sign in use the server | `true` |
| `Access__RemovedRetentionDays` | Days a removed user's data is kept | 30 |
| `Sync__MaxRecordBytes` | The largest contact or calendar entry, photo included, as sent. A guard against abuse, at most 20 MB | 10 MB |
| `Storage__RootPath` | Folder for file content. Mount a volume here | `/data` |
| `Storage__MaxFileBytes` | Largest file a user can upload | 1 GB |
| `Storage__MaxUserBytes` | Most a user can store in total | 10 GB |
| `Storage__MaxThumbnailBytes` | Largest thumbnail kept for a file. Thumbnails do not count towards a user's limit | 256 KB |
| `Storage__DeletedRetentionDays` | Days a deleted file can still be restored | 30 |
| `Storage__IncompleteUploadRetentionDays` | Days an interrupted upload can still be continued | 7 |
| `Storage__MinFreeBytes` | Free disk space that uploads must leave | 1 GB |
| `Telemetry__Enabled` | Send traces, metrics and logs to your collector. See Telemetry | `false` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | The collector's address, such as `http://collector:4317`. The other [standard variables](https://opentelemetry.io/docs/specs/otel/protocol/exporter/) apply too | required with telemetry on |

With SQLite, the server creates the database file and its tables when the file is missing, so there is nothing to set up: give it the three `Authentication__` settings and a volume at `/data`, which holds the database and the files. A folder of this computer mounted there must be writable by user 1654. An existing one is only updated, as under Upgrading.

For PostgreSQL and SQL Server, the server does not create the tables. The `database/` folder beside this repository has a script that installs them into an empty database (`install.sh`), and an image for each that comes with them.
