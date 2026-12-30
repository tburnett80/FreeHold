# Architecture

Read when you need to know where code lives or how a request flows.

## Overview

A three-layer design, close to the IDesign Method (Managers, Engines, Resource Access), built as small pipeline steps. A component is designed right when a unit test can inject mocked dependencies, feed it input and measure a predictable output. Decide how you will test a component before you write it.

The core lives in a class library, separate from the applications that call it (Web API, CLI or others).

```
Application (Web API, CLI)
        |
     Manager
      |     \
      |    Engine
      |     /
     Accessor  ->  database, API, cache, disk
```

## Projects

```
src/FreeHold.Api              Web API: controllers, HTTP concerns, startup wiring
src/FreeHold.Core             class library: Managers, Engines, Accessors, DTOs
src/FreeHold.AppHost          Aspire: starts the server and its containers locally
src/FreeHold.ServiceDefaults  health checks, logging and metrics setup for the API
src/tests/FreeHold.Tests      one test project (see TESTING.md)
dev/                          settings for local development and test containers
scripts/                      Bash scripts; test.sh runs the tests in a container
```

- The schema and data scripts for PostgreSQL and SQL Server live beside this repository, in `../database/`, with an image per database that applies them. The server never runs them. SQLite's table script is in `src/FreeHold.Api/Setup/`, and the server runs it to create a missing database.
- Layers and Accessor implementations are separated by namespace inside `FreeHold.Core`, not by project (for example `FreeHold.Core.Accessors.Postgres`).
- `FreeHold.Core` has no HTTP or ASP.NET Core dependencies. The API extracts what it needs from the request (user identity, headers, body stream) and passes it into the core as parameters.
- `FreeHold.AppHost` is for local development only and is never deployed. Containers the server needs, such as a database or Redis, are added there.
- Split a namespace into its own assembly only when size justifies it.

## Layers

| Layer | Responsibility | May call |
|---|---|---|
| Manager | Facade for a higher-level feature. Orchestrates; very light logic. | Engines, Accessors |
| Engine | Reusable logic: data in, transformed or result data out. | Accessors |
| Accessor | Abstracts an external source of data. | External services only |

- Managers never call Managers. Engines never call Engines or Managers. Accessors never call other Accessors, Engines or Managers.
- Applications (such as API controllers) call Managers.

### Managers

- Return DTOs owned by the Manager's library.
- A Manager method may be a simple pass-through to an Accessor.

### Engines

- Call an Accessor whenever they need to load or persist external data.
- Hold the logic that most needs unit test coverage.

### Accessors

- Contracts are generic and named for their purpose, for example `GetProfileAsync(int id)`. Queries, drivers and other product differences stay inside the concrete class.
- Every supported product has its own concrete class behind the shared interface, for example `PostgresUserAccessor` and `SqlServerUserAccessor`. This holds even when their code is the same today: a change for one product must not put another at risk. Do not merge them or give them a shared base class.
- The interface declares the inputs and the shape of the result. Managers and Engines use only the interface and never know which product is behind it.
- Target protocols and standards over products.
- Return DTOs owned by the logic layer, never persistence or vendor models.

## Dependency injection

- Every Manager, Engine and Accessor has an interface and is resolved through IoC.
- Follow SOLID. To add support or make a risky change, write a new class that implements the contract and switch the registration.
- Configuration drives the wiring. At startup it is bound to validated models first; the registrations are then built from those models, with the concrete classes the chosen settings need. `Database:Provider` chooses SQLite (the default), PostgreSQL or SQL Server.
- Only the setup extensions look at such a setting. Nothing resolved from IoC checks which product is in use.
- Extension methods do the registration and setup. They sit outside the three layers.

## Pipelines and data

- Design operations as a sequence of steps, so steps can be added as scope changes.
- Pass file content as streams between steps.

## Partial failure

An operation that fails part way is rolled back. For example, if the file is saved but the metadata update fails, the Manager undoes the file change where possible.

An upload runs in this order, so a listed file always has its content:

1. Write the content to `incoming/<user id>-<file id>` while computing its checksum. Once it has the stated size, move it to `incoming/<storage key>`.
2. Compare size and checksum with what the client stated.
3. Move the content into the library, in the folder for the month it was taken (see below).
4. Add the file to the database, checking the user's limit again in the same transaction.

- When the content stops arriving, what did arrive is kept, so the upload can be continued (see below).
- Any other failure before step 4 removes the content.
- If step 4 fails without a clear answer, the content is removed only once the database confirms that no file uses it.
- If the process stops part way, or the undo fails, unused content can stay on disk. It is never listed, and trying the upload again stores a second copy. Only what is left in `incoming/` is cleaned up.

### Interrupted uploads

1. The client asks `HEAD /api/v1/files/{id}/upload`. `Upload-Offset` says how many bytes the server has.
2. It sends the usual `PUT` with that `Upload-Offset` and only the bytes after it. The other headers describe the whole file.
3. The server checks the size and checksum of the whole file, as above.

- Without the header, or with 0, an upload starts again.
- A wrong offset is refused with 409 `offset_mismatch`, which gives the right one.
- A lost connection often stays open on the server. So a request that continues from where the upload now stands takes it over: the older one is stopped, and the newer one waits for it to let go before writing. At another offset it is refused with 409 `upload_in_progress`.
- A request that sends the whole file while another is receiving it is received apart and cannot be continued.
- An upload that sends nothing for 60 seconds is given up with 408 `upload_stalled`, keeping what arrived. Kestrel's minimum data rate does not do this: it is an average over the whole request.
- One server process is assumed.
- For a file that is already stored, the offset is its size.
- An incomplete upload is removed `Storage__IncompleteUploadRetentionDays` (7) after its last byte, by the clean-up that empties the bin. It does not count towards the user's limit, only towards the free disk space that must remain.
- The header names follow the IETF resumable upload draft, but the protocol is FreeHold's own.

## The library

Files are kept as `library/<user's internal id>/<year>/<month>/<name>`, or in `Undated/` when the client gives no date, so they can be read straight from the disk. A user may instead choose a folder of their own (see below).

- The client says when a photo was taken (`FreeHold-Taken-At`). The server never reads content to find out.
- `LibraryPathEngine` makes names that Linux, Windows and macOS accept. The database keeps the name as sent.
- A name that is taken, ignoring case, gets a number, such as `IMG_1 (2).HEIC`. One server process is assumed.
- The path is stored with the file. Moving or renaming files by hand breaks downloads.
- Files stored before the library have no path and stay in `content/`.

### Chosen folders

| Call | Effect |
|---|---|
| `PUT /api/v1/files/{id}` with `FreeHold-Folder` | keeps the file in that folder, such as `Family/Scans`, creating it if needed |
| `GET /api/v1/files/folders` | lists every folder that holds a file, and those above them |
| `GET /api/v1/files?folder=Family/Scans` | lists the files directly in one folder, spelled as the folder list gives it. Paged with `after` like the whole list |

- The header is percent-encoded UTF-8, relative to the user's own folder. A continued upload sends it again.
- A folder is checked, never rewritten: 400 `invalid_folder` for an empty part (also a leading or trailing `/`), a leading or trailing dot or space (also `.` and `..`), `<>:"\|?*` or a control character, a Windows device name, a part over 200 bytes, more than 10 parts or 500 characters.
- A folder that differs from an existing one only in case or Unicode form is that one. New names are stored composed (NFC).
- 409 `folder_unavailable` when a file has the name of a part, or a part is a link. A link at the user's own folder, set up by the server's owner, is allowed.
- `2026/12` or `Undated` may be chosen: a folder is one folder, however its files got there. In a year's folder, a file named like a month gets `_` in front, so the month's folder can still be made.
- A file already stored under the id stays where it is, whatever folder a repeat names. Files and folders are not moved or renamed.
- Folders are listed from the database, so one whose files are all in the bin or erased is not shown.

## Thumbnails

A client may give each stored file one thumbnail, which it makes itself. The server stores the bytes and gives them back as `application/octet-stream`: it never makes one or reads one, so a client can encrypt them.

| Call | Effect |
|---|---|
| `PUT /api/v1/files/{id}/thumbnail` | stores or replaces it. Needs `Content-Length` and `Content-Digest`. 204 |
| `GET /api/v1/files/{id}/thumbnail` | returns it, also while the file is in the bin. 404 `thumbnail_not_found` |

- The file is uploaded first, so a file stored earlier can get a thumbnail at any time. Listings say which files have one (`hasThumbnail`).
- They are kept as `thumbnails/<first two characters>/<storage key>`, apart from the library. The database does not know about them.
- A thumbnail arrives in `incoming/` and replaces the earlier one in one step once its size and checksum match.
- One may be at most `Storage__MaxThumbnailBytes` (256 KB). They do not count towards the user's limit.
- Erasing a file erases its thumbnail, before its content. An erased file cannot get one.

## Deleting

| Call | Effect |
|---|---|
| `DELETE /api/v1/files/{id}` | moves the file to the user's bin |
| `GET /api/v1/files/deleted` | lists the bin, with when each file will be erased |
| `POST /api/v1/files/{id}/restore` | takes a file out of the bin |
| `DELETE /api/v1/files/deleted/{id}` | erases one file for good |
| `DELETE /api/v1/files/deleted` | empties the bin |

A file in the bin is not listed or downloadable, stays where it is in the library, and still counts towards the user's limit. The server erases it after `Storage__DeletedRetentionDays` (30), checking as it starts and then every hour.

Erasing marks the row first, so nothing can restore the file, then moves the content to `erased/<storage key>` and empties it, which frees its space. The empty file records that the content is gone: its old name in the library may since belong to a newer file, which erasing again must leave alone. Keep `erased/` and `thumbnails/` with `library/` when copying or restoring storage. The row stays, because the server's database account cannot remove rows, and its id cannot be used again.

An erase cut short, by a crash or a full disk, is finished when the client asks again or at the next clean-up.

## Contact and calendar sync

The server detects changes without reading content. Each record has:

| Field | Purpose |
|---|---|
| Internal ID (sequential) | Database key; never leaves the server |
| Public ID (random GUID) | Identifies the record to clients |
| Version | Increases with every change |
| Edit time | When the user made the change; the last update wins |
| Deleted flag | Lets a delete sync and be undone |
| Content | The whole record, encrypted by the client if encryption is on |

- A client asks for everything changed since its last sync.
- A client sends the version it started from, so the server can tell when another device changed the record first.
- Clients find duplicates themselves, since only they can read the content.

## Outside the layers

Not everything fits these three layers. Discuss exceptions during design. Keep it simple and do not over-complicate.

## To be defined

- Specific pipeline patterns.
- File sync protocol.
- Cleaning up unused content, other than abandoned uploads.
