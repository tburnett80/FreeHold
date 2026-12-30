# Roadmap

Read when deciding what to build next or whether something belongs in the current phase.

The order of work, not dates. Requirement numbers refer to `REQUIREMENTS.md`. Each phase gets its own spec when it starts; later phases stay loose until then.

The first release is phases 0 to 6. Until phase 4 is done, nobody should rely on FreeHold as their only copy: accounts created earlier cannot turn encryption on and will have to be recreated.

## Phase 0: Foundation

**Goal:** an empty server that builds, tests and runs the same way everywhere.

- Solution with the API, core and test projects.
- Aspire for local development. Containers are added there when a phase needs them.
- `scripts/test.sh` and Dockerfile.
- Health endpoint.

**Done when:** a clean checkout builds, passes `./scripts/test.sh` and answers the health check in Docker.

## Phase 1: Prove it works

**Goal:** one iPhone backs up one file and gets it back.

- Server: sign-in, upload, list and download, with each user limited to their own data.
- Limits on file size and on each user's total, on by default.
- A PostgreSQL image that creates the tables, separate from the server.
- SQLite as a supported database and the default, so a small server needs no database server. The server creates the database file when it is missing.
- Anyone who can sign in may use the server; approval comes in phase 2.
- App: the iPhone app, doing only this, installed on a real phone.
- An API description the apps can build against.
- CI that builds and tests the server and the app's core package on every change.
- A published container image for the server, for x64 and 64-bit ARM. No database image is published, because users choose their database.
- A Bash script that starts everything needed with Docker Compose from published images, without building anything.
- First `age` trial: encrypt and decrypt a large video on an iPhone.

**Covers:** the first part of R1, R5, R22 and R23.

**Done when:** a file uploaded from an iPhone is downloaded to a freshly installed app and is identical.

## Phase 2: Administration

**Goal:** someone can run the server from a browser, without editing files or the database.

- Admin web interface: access requests, storage limits, user removal, storage use and server health.
- Admin users, as many as wanted, are named in the server's settings during setup. There is no default admin account or credentials.
- Admin rights, checked by the server on every admin request.

**Covers:** R21, R22, R24, R27, R28, R29.

**Done when:** an admin can approve a new person, set their limit and remove them using only the browser, and an ordinary user cannot do any of it.

## Phase 3: Photos and videos

Built before phase 2, because it changes how files are stored and uploaded (decided 2026-12-29).

**Goal:** an iPhone's photos and videos back up without the user thinking about it.

- Automatic backup that resumes after interruptions.
- Files on the server in a folder for each year and month, and a year and month view in the app.
- Restoring many items into Photos, and deleting a backup from the app, with a bin that is emptied after 30 days.
- First trial with real users, all on iPhone. They keep their existing photo backup running.
- Delete settings, and letting users change how long deleted items are kept.
- The user and admin are told when a limit or the disk is full. Uploads already stop then, from phase 1.
- The warning that unencrypted data is readable by whoever runs the server.

**Covers:** R1, R5, R6, R7, R17, R20, R23.

**Done when:** a full photo library survives lost connections and a full disk, and restores completely.

## Phase 4: Encryption

**Goal:** users can choose at setup to make their data unreadable to whoever runs the server.

- Create or import a key pair, and back up the private key.
- Encrypt on upload and decrypt on download, on the phone.
- Restore to another device from the key backup.

**Covers:** R10, R11, R12, R13, R14, R15, R16, R25, R26.

**Done when:** encrypted photos restore to a new device using only the server and the key backup, and also open with a standard `age` tool.

## Phase 5: Android

**Goal:** the Android app does everything the iPhone app does.

- The Android app, covering phases 1, 3 and 4.
- Full `age` trial: a large video encrypted on each platform decrypts on the other.

**Done when:** a user can move from iPhone to Android, or back, and restore everything.

## Phase 6: Contacts and calendar

**Goal:** contacts and calendars stay the same on all of a user's devices.

- Contacts first, then calendar.
- First connection: pull from the server, add what is only on the device, and handle duplicates.
- Conflicts and recoverable deletes.

**Covers:** R3, R4, R8, R18, R19, and R20 for contacts and calendar entries.

**Done when:** changes and deletes made on an iPhone appear on an Android phone, and the reverse, with encryption on and off.

## Later

In no particular order:

- Other files, and backup or sync settings per folder (R2, R9).
- Turning encryption on or off for an existing account.
- Web client where users see their own data.
- Sending the private key directly from one phone to another.

## Risks to settle early

| Risk | Settled in |
|---|---|
| iPhone builds need macOS, probably through a CI service, and an Apple developer account. Debugging on a real phone is harder without a local Mac | Start of phase 1, by getting an empty app onto a phone |
| iPhones limit background work, so automatic backup may be slow or need the app open | Phase 3, tried out in phase 1 |
| The mobile `age` libraries may be too immature | Phases 1 and 5 |
| iPhone and Android store contacts differently, so some fields may not carry over | Start of phase 6 |
