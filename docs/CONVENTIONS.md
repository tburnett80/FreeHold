# Code conventions

Read the sections your diff can violate. Where code exists, follow local patterns first.

## Naming and types

- Name types by layer: `*Manager`, `*Engine`, `*Accessor`, each with a matching `I*` interface.
- Concrete classes are `sealed`; change behaviour by writing a new implementation of the interface.
- DTOs are records.
- Async methods end in `Async`.

## Methods

- Every async method takes `CancellationToken cancellationToken = default` and passes it on.
- Format and parse machine-readable values with `CultureInfo.InvariantCulture`.

## Error handling

- Catch only the exceptions you can handle. Never swallow the rest.
- The API turns errors into `ProblemDetails` responses without stack traces or internal messages.
- Accessors do not let vendor exception types reach the Manager or Engine that called them.

## PII

- No PII in logs, exception messages, trace tags or committed screenshots. Use ids and counts.
