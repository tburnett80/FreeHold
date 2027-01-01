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
src/FreeHold.ServiceDefaults  health checks, logging and telemetry setup for the API
src/tests/FreeHold.Tests      one test project (see TESTING.md)
dev/                          settings for local development and test containers
scripts/                      Bash scripts; test.sh runs the tests in a container
```

- The schema and data scripts for PostgreSQL and SQL Server live beside this repository, in `../database/`, with an image per database that applies them. The server never runs them: it updates existing databases with its own scripts in `src/FreeHold.Api/Setup/Updates/`. SQLite's table script is in `src/FreeHold.Api/Setup/`, and the server runs it to create a missing database.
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

- A client that cannot stream a request body, such as a browser, sends a large file in pieces: each `PUT` has `Upload-Length`, the size of the whole file, and the bytes from `Upload-Offset`. The server answers 204 with the new `Upload-Offset` until the last piece. A piece that goes past the length is refused with 400 `invalid_offset`.
- Without the header, or with 0, an upload starts again.
- A wrong offset is refused with 409 `offset_mismatch`, which gives the right one.
- A lost connection often stays open on the server. So a request that continues from where the upload now stands takes it over: the older one is stopped, and the newer one waits for it to let go before writing. At another offset it is refused with 409 `upload_in_progress`.
- A request that sends the whole file while another is receiving it is received apart and cannot be continued.
- An upload that sends nothing for 60 seconds is given up with 408 `upload_stalled`, keeping what arrived. Kestrel's minimum data rate does not do this: it is an average over the whole request.
- One server process is assumed.
- For a file that is already stored, the offset is its size.
- An incomplete upload is removed `Storage__IncompleteUploadRetentionDays` (7) after its last byte, by the clean-up that empties the bin. It does not count towards the user's limit, only towards the free disk space that must remain.
- Once a file is stored, what is left of another upload of it is removed at once. One still being received when the file was stored is removed when that request ends.
- The header names follow the IETF resumable upload draft, but the protocol is FreeHold's own.

## The library

Unencrypted files are kept as `library/<user's internal id>/<year>/<month>/<name>`, or in `Undated/` when the client gives no date, so they can be read straight from the disk. A user may instead choose a folder of their own (see below). Encrypted files get random names and no folders (`ENCRYPTION_API.md`); `scripts/rebuild-encrypted.sh` puts them back under their own names with the user's private key.

- The client says when a photo was taken (`FreeHold-Taken-At`). The server never reads content to find out.
- `LibraryPathEngine` makes names that Linux, Windows and macOS accept. The database keeps the name as sent.
- A name that is taken, ignoring case, gets a number, such as `IMG_1 (2).HEIC`. One server process is assumed.
- The path is stored with the file. Moving or renaming files by hand breaks downloads.
- Files stored before the library have no path and stay in `content/`.

### Chosen folders

| Call | Effect |
|---|---|
| `PUT /api/v1/files/{id}` with `FreeHold-Folder` | keeps the file in that folder, such as `Family/Scans`, creating it if needed |
| `GET /api/v1/files/folders` | lists every folder that holds a file or was created, and those above them |
| `GET /api/v1/files?folder=/` | lists the files at the top of the library, the user's own folder |
| `GET /api/v1/files?folder=Family/Scans` | lists the files directly in one folder, spelled as the folder list gives it. Paged with `after` like the whole list |

- The header is percent-encoded UTF-8, relative to the user's own folder. A continued upload sends it again.
- A folder is checked, never rewritten: 400 `invalid_folder` for an empty part (also a leading or trailing `/`), a leading or trailing dot or space (also `.` and `..`), `<>:"\|?*` or a control character, a Windows device name, a part over 200 bytes, more than 10 parts or 500 characters.
- A folder that differs from an existing one only in case or Unicode form is that one. New names are stored composed (NFC).
- 409 `folder_unavailable` when a file has the name of a part, or a part is a link. A link at the user's own folder, set up by the server's owner, is allowed.
- `2026/12` or `Undated` may be chosen: a folder is one folder, however its files got there. In a year's folder, a file named like a month gets `_` in front, so the month's folder can still be made.
- `/` is the top of the library. There, a file named like a year or `Undated` gets `_` in front.
- A file already stored under the id stays where it is, whatever folder a repeat names.
- Folders with files are listed from the database, so one whose files are all in the bin or erased is only shown when it was also created.
- The server refuses no duplicate name. A client that offers to replace a file uploads the new one and deletes the old.

### Renaming, moving and empty folders

| Call | Effect |
|---|---|
| `PUT /api/v1/files/{id}/details` | renames or moves one file: `{name?, folder?}`, or `{key, info}` for an encrypted one |
| `GET /api/v1/folders` | lists the folders the user created |
| `PUT /api/v1/folders/{id}` | creates, renames or moves one: `{path}`, or `{key, info}` |
| `DELETE /api/v1/folders/{id}` | removes it, never a file |

- Moving gives the content a second name (a hard link, or a copy where there is none), points the row at it, then removes the old one. It counts as a change in `files/changes`.
- There is no call that moves a folder: the client moves its files one by one, then changes the stored folder.
- Created folders are kept as `folders/<user id>/<id>.json` (`ENCRYPTION_API.md` says how for an encrypted account).

## Thumbnails

A client may give each stored file one thumbnail, which it makes itself. The server stores the bytes and gives them back as `application/octet-stream`: it never makes one or reads one, so a client can encrypt them.

| Call | Effect |
|---|---|
| `PUT /api/v1/files/{id}/thumbnail` | stores or replaces it. Needs `Content-Length` and `Content-Digest`. 204 |
| `GET /api/v1/files/{id}/thumbnail` | returns it, also while the file is in the bin. 404 `thumbnail_not_found` |
| `DELETE /api/v1/files/{id}/thumbnail` | removes it and keeps the file. 204, or 404 `thumbnail_not_found` |

- The file is uploaded first, so a file stored earlier can get a thumbnail at any time. Listings say which files have one (`hasThumbnail`).
- They are kept as `thumbnails/<first two characters>/<random id>`, apart from the library. The file's row names the current one.
- A thumbnail arrives in `incoming/` and replaces the earlier one in one step once its size and checksum match.
- One may be at most `Storage__MaxThumbnailBytes` (256 KB). They do not count towards the user's limit.
- Erasing a file erases its thumbnail, before its content. An erased file cannot get one.

## Access and administration

| Call | Effect |
|---|---|
| `GET /api/v1/account` | the caller's status, whether they are an admin, use, limits, retention and public key. A new caller becomes a request for access |
| `PUT /api/v1/account/settings` | `{deletedRetentionDays}`, 1 to 3650, or null for the server's |
| `GET /api/v1/admin/overview` | disk, totals, users waiting or near their limit, limits in effect and as set, version |
| `GET /api/v1/admin/users` | everyone, with what they use. Never files or their names |
| `POST /api/v1/admin/users/{id}/approve`, `decline`, `remove` | approving also undoes the other two |
| `PUT /api/v1/admin/limits`, `users/{id}/limits` | `{storageLimitBytes, fileLimitBytes}`: null for the default, -1 for none |
| `GET /api/v1/admin/sign-in` | the provider and the client the Admin page signs in as (`Admin__ClientId`). No token needed |

- Calls for files and records are refused with 403 `approval_pending`, `access_declined` or `access_removed`. This is checked on every request.
- A limit of a user's own comes first, then the one an admin set for everyone, then the server's settings.
- A removed user's files and records are erased `Access__RemovedRetentionDays` (30) after the removal, by the hourly clean-up. A user named an admin since is approved again instead.

## Web app

`FreeHold.Web/` is a single page at `/app/` (`/` redirects there). It uses the same API as the phones and holds no data of its own.

It shows one folder at a time, at `#library/<folder>`. On an account that is not encrypted it asks the server for that folder only (`files/folders`, `files?folder=`) and for the bin (`files/deleted`). The server is told no folders of encrypted files, so for those it reads the whole list of details once (`files/changes`), then only what changed, and sorts it into folders itself. Folders fill as that first read goes on. The details are opened on threads of their own and kept in the browser's database (IndexedDB), sealed with a key derived from the private key, so they stay after sign-out and only that key reads them.

| Call | Effect |
|---|---|
| `GET /api/v1/web/sign-in` | the provider and the client the web app signs in as (`Web__ClientId`, else `Admin__ClientId`). No token needed |
| `GET /api/v1/files/{id}` with `Range` | 206 with that part, without `Content-Digest`. For playing video and reading headers |

- Admins have an Admin page at `#admin`; `account` says who is one, and the server checks every admin call. It needs no key, so on an encrypted account an admin reaches it without giving one.
- Signing in from `#admin` uses the Admin client with the return address `/admin/`, as providers set up for the earlier separate admin page allow. The server redirects `/admin/` to `/app/#admin`, keeping the query.
- `engines/` reads `age`, works out the same codes as the iPhone app, and sorts them into folders and names them. `accessors/` sign in, call the server, hold the key, and save or play output. `managers/` tie them together.
- Uploading sends one file at a time, in pieces, and goes on from where a broken connection left it. On an encrypted account `engines/seal.ts` seals each piece in the page as the iPhone app would, byte for byte, so the whole file is never held.
- Renaming or moving a folder is done file by file. Folders that hold no files are stored through `/api/v1/folders`; their names are sealed on an encrypted account.
- A contact is replaced by uploading its changed file, which is checked to be one the iPhone app can read.
- Over plain HTTP a browser offers no cryptography of its own, so `engines/plainHttp.ts` makes the `age` library use its own. Use nothing that needs a secure page without a fallback.
- The key stays in memory. It is written to the tab's session storage only while the page unloads, and taken back only for a reload.
- Where the page is secure (HTTPS or localhost), a service worker (`public/sw.js`) streams decrypted content to disk or a player as the page decrypts it. The worker holds no key or token. Elsewhere the whole file is gathered first.
- A whole download is checked against the stored checksum and, on an encrypted account, the content tag. The last piece is held back until then.
- Several files download as one zip, built in the browser.
- HEIC pictures that the browser cannot read are decoded by `libheif` in a worker of its own. It ships unmodified in `vendor/libheif/` with its licence.
- Text, code, PDF and audio open with the browser's own tools. Anything that could run script, such as HTML or SVG, is only shown as text, and a PDF's address is always typed as a PDF. A PDF opens in a tab of its own, so the content policy needs no frames.
- Settings links to the notices (`/app/licenses.txt`, written by the build) and to the source of the running version. The build fails for a shipped web package with no notice, and a test for a server package that `src/THIRD-PARTY-NOTICES.txt` does not name.
- A PDF's small picture is its first page, drawn by PDF.js, which is loaded only when a PDF is met. It is made on upload, or the first time a PDF without one is opened. The policy allows no WebAssembly there, so its decoders run as plain script from `vendor/pdfjs/`.

## Encryption

`ENCRYPTION_API.md` has the calls, the layout on disk and how work is picked up after a crash. In short:

- The server stores the user's age public key and never has a private key. Clients decrypt. The server encrypts only when encryption is turned on for data it already holds.
- `EncryptionManager` does that work, one item at a time, run by a background worker every few seconds. It also serves key replacement, where the device rewrites each item's age header and the server keeps the payload.
- Every change of stored bytes writes a new copy, points the row at it, then deletes the old one, which the row notes until it is gone (`ReplacedCopyEngine`). Names are worked out from the item and the key, so work that stopped halfway is done again in place.
- `AgeEngine` writes the age format with BouncyCastle and reads headers. It cannot decrypt.
- Sizes and checksums are of the stored bytes.
- A resumed upload must continue the same bytes, so a client either encrypts the same content to the same bytes, as the iPhone app does, or keeps the encrypted copy until the upload is done. `FreeHold-Content-Tag` (64 lowercase hex characters, such as an HMAC of the plain content) comes back as `contentTag` in listings, to recognise content already sent.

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

## Listing what changed

So that a client can keep its own copy of a user's list, every write to a file's row gives it the next `version` among that user's files, under the same lock as adding a file, so a lower version never appears after a higher one. Background work counts too: encryption, key swaps, thumbnails, the bin's clean-up.

`GET /api/v1/files/changes?list={list}&after={version}&limit={1 to 500, default 500}` answers `{ "list", "files", "next", "more", "liveCount" }`.

- `files` are in the order they changed. A file that is stored or in the bin is as the other lists give it; an erased one is only `{ "id", "erased": true }`.
- Send `list` and `next` with the following request. `list` is opaque text. When nothing changed, `files` is empty and `next` equals `after`.
- The first request has no `list` and `after=0`. It may include erased files.
- `more` says to ask again now. A file that changes during paging comes again later: the latest entry for an id wins.
- `liveCount` counts files neither deleted nor erased. A client whose own count differs after the last page should start again.
- 409 `list_reset`: the list is not this one, `after` is higher than any version, or `after` is above 0 without a `list`. The client forgets its copy and asks as the first time.

A rebuilt database makes new lists by itself. One restored from a backup cannot be told apart from the one it was, so whoever restores it gives every user a new list (`README.md`).

## Contact and calendar sync

The server detects changes without reading content. `{kind}` is `contacts` or `events`. `ENCRYPTION_API.md` has what an encrypted account adds.

| Call | Effect |
|---|---|
| `GET /api/v1/sync/{kind}?list=&after=&limit=` | `{list, records, next, more}`: what changed after a version, deletes included. Start with no `list` and `after` 0 |
| `PUT /api/v1/sync/{kind}/{id}` | `{content, editedAt, baseVersion}` adds, changes or brings back a record |
| `DELETE /api/v1/sync/{kind}/{id}?editedAt=&baseVersion=` | deletes it, keeping the content |
| `GET /api/v1/sync/{kind}/replaced`, `DELETE .../replaced/{entryId}` | versions kept from a conflict, and erasing one |
| `DELETE /api/v1/sync/{kind}/deleted/{id}` | erases a deleted record for good |

| Field | Purpose |
|---|---|
| `id` | random GUID the client chooses |
| `version` | rises with every change to any of the user's records |
| `editedAt` | when the user made the change |
| `contentEditedAt` | when the content was edited; a delete leaves it |
| `deletedAt` | lets a delete sync and be undone |
| `content` | the whole record as base64, encrypted by the client if the account is |

- `list` is the one `GET /api/v1/files/changes` gives. Answering 409 `list_reset` (another list, a version above the user's highest, or `after` without a list) means the database was rebuilt or restored: the app forgets its positions and versions, asks again from 0, and sends what the server lacks. It never takes a missing record for a deleted one.
- The last change to arrive wins. When it did not start from the current version, the version it replaced is kept until the user's retention ends.
- Each record's content is a file of its own under `records/`; the database holds only what is needed to sync it.
- A record or kept version whose file is gone is returned with `contentMissing` true and `content` null, never as empty. A `PUT` with the current version stores it again.
- A write is noted under `pending/` until its row is saved. A note older than the retention of unfinished uploads has its file removed, if no row knows of it.
- Deleted records are erased after the user's retention, leaving an empty `content`. The row and its version stay, so a device that was away longer still learns of the delete.
- A page holds at most 4 MB of content, or one record. Ask again while `more` is true.
- A record is at most `Sync__MaxRecordBytes` (10 MB), only to guard against abuse. Records and kept versions count towards the user's storage limit, and saving one is refused with 507 `user_limit_reached` when it does not fit.
- Clients find duplicates themselves, since only they can read the content.

## Memory

The server is meant to run on a small computer: 512 MB is enough, also with many large records.

- A request whose body or answer can hold whole records takes a turn (`[LargeContent]`), one for each 160 MB the server may use, at most 8. Others wait; none are refused. A body still arriving, and an answer still being sent, wait in `spool/` under the storage folder, so a slow client holds no turn. It is emptied at start.
- A `byte[]` in a request is not validated element by element.
- Kestrel must never buffer an answer that has not started, or running out of memory can make answers hold each other's bytes (`UseOwnResponseBuffers`, which says why).

## Outside the layers

Not everything fits these three layers. Discuss exceptions during design. Keep it simple and do not over-complicate.

## To be defined

- Specific pipeline patterns.
- File sync protocol.
- Cleaning up unused content, other than abandoned uploads.
