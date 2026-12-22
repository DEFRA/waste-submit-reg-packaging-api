# Review checklist — waste-submit-reg-packaging-api

Roughly most-severe first. Each item names where the real pattern lives so you
can compare the change against it. `CLAUDE.md` is the fuller statement of each
rule.

## 1. Access control and request safety

- **Every endpoint keeps the ACL.** A query has
  `.RequireAuthorization(ModulePolicies.Read)`, a command `ModulePolicies.Write`.
  Flag any new `.AllowAnonymous()`: the only ones are health and the CDP
  uploader's callback, which a secret token in its URL protects
  (`docs/packaging_workflow.md`).
- **The acting user is checked.** An endpoint where a user acts on or reads one
  organisation's data has `.RequireProducer()` or `.RequireRegulator()`, and
  the handler checks the producer's own organisation. The user headers
  (`X-User-Id`, `X-User-Type`, `X-Organisation-Id`) are a placeholder trust
  model: flag anything that builds more on them.
- **No sensitive data in logs.** No API keys, tokens, the uploader's callback
  token, user header values or full upstream payloads in log messages.
- **SQL is parameterised.** Raw SQL through EF Core uses
  `FromSql`/`SqlQuery` with interpolated parameters, never string
  concatenation or `FromSqlRaw` with user input.

## 2. The API contract

- **New endpoints start `.Unpublished()`**, with a `.WithName(...)` and a
  `.WithSummary(...)`. Removing `.Unpublished()` is a team decision, not part
  of a code change: flag it.
- **The v1 snapshot** (`OpenApiTest.The_v1_document_matches_the_approved_contract.verified.json`)
  changes only when the change says why. In published endpoints, fields and
  enum values are only ever added, never renamed or removed.
- **REST API conventions are followed**. Taken from https://eaflood.atlassian.net/wiki/spaces/EDIA/pages/6646202832/REST+API+Conventions
- **The frontend routes on `nextStep`.** Flag new state the frontend would have
  to interpret instead of a new `PackagingNextStep` value.

## 3. The use case slice

- It copies a reference slice (`CLAUDE.md`, "Copy an existing slice"): a public
  sealed `XxxRequest` with DataAnnotations in `Endpoints/`, a thin endpoint,
  and an `internal sealed` command or query with its handler in one folder
  under `Application/`.
- **Request types are public.** The .NET 10 validation generator skips internal
  ones, so the request would reach the handler unvalidated.
- **Validation is in the right place** (`docs/project_architecture.md`,
  "Validation happens in three places"): shape in the request, who in the
  endpoint filter, application rules in the handler, invariants in the
  aggregate.
- The endpoint returns `result.IsSuccess ? TypedResults.X(...) : result.Error.ToProblem()`
  and holds no logic.

## 4. Domain and errors

- **Expected failures are a `Result`/`Error`, never an exception.** An exception
  becomes a 500.
- Errors live in the module's `XxxErrors` class with a stable `errorCode`
  (`registration.not_found`). Flag a changed or reused code: callers switch on
  them.
- **State changes go through an aggregate method** in `Domain/` that checks the
  current status, changes it, records history and calls `Raise(...)`. A bad
  transition is a 409 Conflict.
- Domain code does not depend on EF Core or ASP.NET.
- No invented domain terms: DirectProducer, ComplianceScheme, submission period,
  data collection period.
- **Time comes from `TimeProvider`**, not `DateTime.Now`/`UtcNow`, so tests can
  fix the clock. Watch for local-time and UK time-zone (BST) assumptions in
  dates and periods.

## 5. Persistence and Liquibase

- **Schema and reference data change only through a new changeset** in
  `changelog/changes/<module>/`, id `<module>-<NNNN>-<what>`, included from
  `changelog/db.changelog.xml`. A changeset already on `main` is never edited.
- Columns are snake_case; tables carry the module prefix (`reg_`, `pkg_`,
  `fee_`, `period_`).
- The EF configuration matches the changeset (names, types, nullability,
  lengths).
- Packaging has no events table: its file and cycle rows are the history.
  Flag a new one.

## 6. Module boundaries

- A module references another only through its `*.Contracts` project;
  Registration and Packaging don't reference each other.
- Only request types, the module entry point and the enums they use are
  `public`; everything else is `internal`.
- The host (`WasteSubmitRegPackagingApi`) only wires modules up with
  `AddXxxModule()` and `MapXxxEndpoints()`; no module logic there.

## 7. The packaging workflow

- A change to the Packaging module fits the shape in
  `docs/packaging_workflow.md`, or says plainly that it changes it. Flag a
  quietly added flag, status or table that works round it.
- A change to the workflow updates `docs/packaging_workflow.md` in the same
  change.

## 8. Tests

- New or changed behaviour has a test - preferably a service test
  (`CLAUDE.md`, "Testing"): an `XxxEndpointsTest` in `ServiceTests/` pinning the
  JSON shape, business logic and each success and failure the requirement names. Bug fixes include a test
  that would have failed before.
- Nothing is substituted in `ServiceTests/` except the clock
  (`FixedTimeProvider`) and epr-common-data-api; rows a test needs are saved
  through the real `DbContext`.
- No tests of the framework, a library or default settings, and no "no
  credentials is a 401" test for a new endpoint (`EndpointConventionsTest`
  covers it).
- Test classes are named `XxxTest`, `XxxEndpointsTest` or `XxxDatabaseTest`, and
  shared helpers live in `Support/` and reuse `AclTestFactory`,
  `ServiceFixture` and `TestUsers`. A service test on the database inherits
  `ServiceTestBase`, with no `IClassFixture` or `Assert.SkipWhen` of its own.

## 9. Config and deployment

- New settings are an options class bound with `BindConfiguration(...)`,
  `ValidateDataAnnotations()` and `ValidateOnStart()`, with defaults in
  `appsettings.json`.
- A new required setting or secret needs a matching change in `cdp-app-config`
  — call it out in the summary so the author can raise it.
- New package references are justified (framework first, then a
  well-maintained library), and versions are pinned like the others.

## 10. Conventions

- Comments describe current behaviour, never history ("used to", "replaced").
- No extra hardening, settings or abstractions the requirement didn't ask for.
- Remove dead code, leftover debug output and commented-out blocks.
- Files should not contain more than 500 lines.
- Adhere to clean code and SOLID principles.
