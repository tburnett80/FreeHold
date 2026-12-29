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

1. Write the content to `incoming/` while computing its checksum.
2. Compare size and checksum with what the client stated.
3. Move the content to `content/`.
4. Add the file to the database, checking the user's limit again in the same transaction.

- A failure before step 4 removes the content.
- If step 4 fails without a clear answer, the content is removed only once the database confirms that no file uses it.
- If the process stops part way, or the undo fails, unused content can stay on disk. It is never listed. Nothing cleans it up yet.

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
- File sync protocol, including resuming interrupted uploads.
- Cleaning up unused content.
