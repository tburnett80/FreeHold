# FreeHold
Server process for FreeHold mobile sync to enable private cloud like backup with full data sovereignty. 

## Settings

Set these as environment variables on the container.

| Variable | Meaning | Default |
|---|---|---|
| `Authentication__Authority` | Address of your OpenID Connect provider (HTTPS) | required |
| `Authentication__Audience` | Audience that access tokens must be issued for | required |
| `Authentication__ClientId` | Client that the mobile apps sign in as at your provider. The server tells it to them | required |
| `ConnectionStrings__FreeHold` | Database connection string | required |
| `Database__Provider` | `PostgreSql` or `SqlServer` | `PostgreSql` |
| `Storage__RootPath` | Folder for file content. Mount a volume here | `/data` |
| `Storage__MaxFileBytes` | Largest file a user can upload | 1 GB |
| `Storage__MaxUserBytes` | Most a user can store in total | 10 GB |
| `Storage__MinFreeBytes` | Free disk space that uploads must leave | 1 GB |

The server does not create its database tables. The `database/` folder beside this repository has an image for each supported database that does; see the README in each folder there.
