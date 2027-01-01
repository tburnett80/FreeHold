# Testing

Read when writing, running or reviewing tests.

CI (`.github/workflows/ci.yml`) runs `./scripts/test.sh --sqlite` with `CI=true` on every pull request and every push to `main`, on x64 and 64-bit ARM. It uses only this repository, so it does not run the database tests on PostgreSQL or SQL Server. Run `./scripts/test.sh` yourself for PostgreSQL.

## Tools

- MSTest for all tests.
- Moq for mocks.
- coverlet to measure coverage. Unlike the built-in collector, it also counts libraries that no test loads.
- `WebApplicationFactory` to run the API in process.
- Docker Compose for real dependencies such as PostgreSQL and Keycloak, started before the tests. No in-memory substitutes. Aspire is for local development; tests do not use it.

## Project and categories

One test project, `src/tests/FreeHold.Tests`, with folders that mirror the source namespaces.

Every test has a tier category, set on the class or method:

| Category | Covers | Needs services |
|---|---|---|
| `[TestCategory("Unit")]` | One component with its dependencies mocked | No |
| `[TestCategory("Integration")]` | Anything using a real resource: disk, database, container, the running API | Yes |

More categories (for example mutation or Playwright tests) can be added later.

## What to test how

- **Managers and Engines:** unit tests with mocked dependencies, covering each branch.
- **Accessors:** unit test where the dependency can be mocked. Otherwise write small component tests against a local resource or container, marked `Integration`.
- **Database accessors:** unit tests with a fake connection check mapping and error handling. Integration tests run the SQL on the real database, using the server's own limited account.
- **Slices:** integration tests from a Manager through Accessors to the real service.
- **Full stack:** integration tests through the API.

## Full stack setup

- The test project keeps its own version of the setup extension that `Program.cs` runs, and applies it through `WebApplicationFactory`. Test wiring never ships in the server image.
- Keep it in step with the real extension. One test builds the real registrations with service validation, so a missing registration is caught.
- Most tests use tokens signed with a local key, checked by the real token validation. A small set uses a real Keycloak container to check token validation and access control.

## Running tests

One script, `scripts/test.sh`, runs the tests inside a .NET SDK container. Developers and CI use the same script.

Start the services first. They hold test data only:

`docker compose -f compose.test.yaml up -d --wait`

This uses the image `freehold-postgres:local` and fails if it does not exist. Build it first, as described in `../database/postgres/README.md`.

The tests use PostgreSQL unless told otherwise. SQLite is the server's default database, so run them on it too, with `--sqlite`. It needs no database service or image: the tests create the file the way the server does. SQLite has no accounts, so the test of the server's rights checks nothing there.

To check that everything also works on SQL Server, build `freehold-sqlserver:local` (see `../database/sqlserver/README.md`), start the services with `docker compose -f compose.test.yaml --profile sqlserver up -d --wait`, then run the tests with `--sqlserver`. This is done on occasion, when the developer asks for it. It is most useful after changing SQL, Accessors or the schema. It uses the free Developer edition under Microsoft's licence terms.

The tests of updates to a PostgreSQL database make databases and accounts of their own, as its administrator. They run only with PostgreSQL.

The database is kept in memory. Restarting its container empties it and creates the tables again.

| Command | Runs |
|---|---|
| `./scripts/test.sh` | all tests, coverage and the coverage gate |
| `./scripts/test.sh --sqlite` | all tests, using SQLite instead of PostgreSQL, as CI runs them |
| `./scripts/test.sh --unit` | unit tests only, without the coverage gate |
| `./scripts/test.sh --sqlserver` | all tests, using SQL Server instead of PostgreSQL |

- The script needs Docker. It works on a copy of the repository, uncommitted files included, and writes only to `test-artifacts/`: test results, the coverage report and a summary.
- The test container never gets the Docker socket, which would give it control of the host's Docker. It only joins the network of the services above.
- It also gets a 1 MB disk, for the test that fills one.
- The tests run in the full SDK image, which hides anything missing from the slimmer server image. After changing a driver or the Dockerfile, also try the server image itself.
- The script has no architecture-specific parts, except that SQL Server only runs on x64. It uses the multi-architecture .NET SDK image, so it runs the same on x64 and 64-bit ARM (such as a Raspberry Pi).
- On 64-bit ARM the script skips VSTest's check of its temporary folder, which is [broken there](https://github.com/microsoft/vstest/issues/16657) and fails runs whose tests all passed.
- To test 64-bit ARM from an x64 machine, run `scripts/install-arm-emulation.sh` once (system-wide QEMU setup, not run automatically), then `DOCKER_DEFAULT_PLATFORM=linux/arm64 ./scripts/test.sh`. It is slow.
- Without Docker, run `dotnet test --filter "TestCategory=Unit"`.
- When a required service is unavailable, integration tests report as skipped (`Assert.Inconclusive`).
- In CI (`CI=true`), a missing service or skipped test fails the run.

## Web app

`scripts/web.sh`, run from the repository root, type-checks, tests (Vitest, in `FreeHold.Web/tests/`) and builds the web app in a Node container. CI runs it before building the image. Its coverage report is printed, and new and changed lines need the same 80%. Test names are `Method_Condition_Result`, with made-up keys and data.

`scripts/web.sh dev` serves it on `http://localhost:5191/app/` against the server named in `FREEHOLD_SERVER`, whose sign-in provider must allow that return address.

## Coverage

- At least 80% line coverage on new and changed lines, compared with `main` (set `COVERAGE_BASE` to compare with something else). The script fails below that. CI must fetch enough history to find where the branch started.
- Unit and integration tests both count. Accessors are not excluded; their integration tests cover them.
- Aim for close to full branch coverage. This is a goal; it does not fail the build.
- "No coverage data" in the output means nothing in that file can run, or the test project does not reference its project. Check which.
- A run with skipped integration tests does not show final coverage.

## What must be tested

- Every new behaviour, including its failure paths.
- Every bug fix, with a test that fails without the fix.
- Data integrity: interrupted, resumed, repeated and concurrent uploads; checksum mismatch; full disk.
- Access control: requests with missing, expired or wrongly issued tokens are rejected, and one user cannot reach another's data.
- Paths and names supplied by a client cannot escape the storage root.

## How to write them

- Name tests `Method_Condition_Result`.
- One behaviour per test, laid out as arrange, act, assert.
- Tests are independent and run in any order. Each creates and removes its own data. Database tests use a new user each instead, because the server's account cannot delete.
- No `Thread.Sleep` or real clock: wait on a condition, and inject `TimeProvider`.
- Use made-up data. Never real user files or PII.
