# Testing

Read when writing, running or reviewing tests.

There is no CI pipeline yet. When there is, it runs `./scripts/test.sh` with `CI=true`.

## Tools

- MSTest for all tests.
- Moq for mocks.
- coverlet to measure coverage. Unlike the built-in collector, it also counts libraries that no test loads.
- `WebApplicationFactory` to run the API in process.
- Testcontainers for real dependencies such as PostgreSQL and Keycloak. No in-memory substitutes. Aspire is for local development; tests do not use it.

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
- **Slices:** integration tests from a Manager through Accessors to the real service.
- **Full stack:** integration tests through the API.

## Full stack setup

- The test project keeps its own version of the setup extension that `Program.cs` runs, and applies it through `WebApplicationFactory`. Test wiring never ships in the server image.
- Keep it in step with the real extension. One test builds the real registrations with service validation, so a missing registration is caught.
- Most tests use a fake authentication handler. A small set uses a real Keycloak container to check token validation and access control.

## Running tests

One script, `scripts/test.sh`, runs the tests inside a .NET SDK container. Developers and CI use the same script.

| Command | Runs |
|---|---|
| `./scripts/test.sh` | all tests, coverage and the coverage gate |
| `./scripts/test.sh --unit` | unit tests only, without the coverage gate |

- The script needs Docker. It works on a copy of the repository, uncommitted files included, and writes only to `test-artifacts/`: test results, the coverage report and a summary.
- The first test that uses Testcontainers must also give the script access to the Docker socket. That gives the test container control of the host's Docker, so it is not done before it is needed.
- The script has no architecture-specific parts. It uses the multi-architecture .NET SDK image, so it runs the same on x64 and 64-bit ARM (such as a Raspberry Pi).
- To test 64-bit ARM from an x64 machine, run `scripts/install-arm-emulation.sh` once (system-wide QEMU setup, not run automatically), then `DOCKER_DEFAULT_PLATFORM=linux/arm64 ./scripts/test.sh`. It is slow.
- Without Docker, run `dotnet test --filter "TestCategory=Unit"`.
- When a required service is unavailable, integration tests report as skipped (`Assert.Inconclusive`).
- In CI (`CI=true`), a missing service or skipped test fails the run.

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
- Tests are independent and run in any order. Each creates and removes its own data.
- No `Thread.Sleep` or real clock: wait on a condition, and inject `TimeProvider`.
- Use made-up data. Never real user files or PII.
