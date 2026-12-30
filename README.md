# FreeHold
Server process for FreeHold mobile sync to enable private cloud like backup with full data sovereignty. 

## Image

Each change to `main` publishes `ghcr.io/tburnett80/freehold` for x64 and 64-bit ARM, as `:latest` and by its version, such as `:0.1.2`, and tags that commit `v0.1.2` in git. There is no database image: you choose the database.

The version is also built into the server and is on the image's `org.opencontainers.image.version` label. It comes from the commit subjects since the last tag, so write them as one-line Conventional Commits (`feat: ...`, `fix: ...`, `feat!: ...` for a breaking change). Before 1.0, a breaking change raises the middle number and anything else the last one. Afterwards a breaking change raises the first, `feat` the middle and anything else the last. A tag pushed by hand, such as `v1.0.0`, publishes that number.

## Settings

Set these as environment variables on the container.

| Variable | Meaning | Default |
|---|---|---|
| `Authentication__Authority` | Address of your OpenID Connect provider (HTTPS) | required |
| `Authentication__Audience` | Audience that access tokens must be issued for | required |
| `Authentication__ClientId` | Client that the mobile apps sign in as at your provider. The server tells it to them | required |
| `ConnectionStrings__FreeHold` | Database connection string. For SQLite, the database file, as `Data Source=` and a full path | SQLite: `freehold.db` in `Storage__RootPath` (`/data/freehold.db`). Others: required |
| `Database__Provider` | `Sqlite`, `PostgreSql` or `SqlServer` | `Sqlite` |
| `Storage__RootPath` | Folder for file content. Mount a volume here | `/data` |
| `Storage__MaxFileBytes` | Largest file a user can upload | 1 GB |
| `Storage__MaxUserBytes` | Most a user can store in total | 10 GB |
| `Storage__MaxThumbnailBytes` | Largest thumbnail kept for a file. Thumbnails do not count towards a user's limit | 256 KB |
| `Storage__DeletedRetentionDays` | Days a deleted file can still be restored | 30 |
| `Storage__IncompleteUploadRetentionDays` | Days an interrupted upload can still be continued | 7 |
| `Storage__MinFreeBytes` | Free disk space that uploads must leave | 1 GB |

With SQLite, the server creates the database file and its tables when the file is missing, so there is nothing to set up: give it the three `Authentication__` settings and a volume at `/data`, which holds the database and the files. A folder of this computer mounted there must be writable by user 1654. The server never changes an existing database.

For PostgreSQL and SQL Server, the server does not create the tables. The `database/` folder beside this repository has an image for each that does; see the README in each folder there.
