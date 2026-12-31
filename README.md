# waste-submit-reg-packaging-api

A .NET 10 API that serves aggregated packaging data from approved submissions to the Obligations service. It runs on
CDP in the protected zone, so it is reachable from other CDP services but not from the internet.

It calls [epr-common-data-api](https://github.com/DEFRA/epr-common-data-api)'s `v1/pom/approved-submissions/{periodYear}`
endpoint, or `v1/pom/approved-submissions/{periodYear}/organisation/{organisationId}` for one submitter, and groups
the flat rows into this service's nested shape. The underlying stored procedure keeps only one
obligation row per producer for now (no tie-break between multiple real joiner/leaver events yet - see SUB-410's
`sp_GetApprovedSubmissionsMycWithObligations_ProducerIdFix`), so a producer currently shows at most one event, not its
full join/leave history; that will start returning more once the fix candidate is validated and cut over. The service
is connected to its own Postgres database.

* [Endpoints](#endpoints)
* [Running locally](#running-locally)
* [Configuration](#configuration)
* [Postgres](#postgres)
* [Health checks](#health-checks)
* [Swagger](#swagger)
* [Postman](#postman)
* [Testing](#testing)
* [AI code review](#ai-code-review)
* [CI/CD](#cicd)
* [Project layout](#project-layout)
* [Not used yet](#not-used-yet)
* [Licence](#licence)

## Endpoints

| Endpoint | Returns |
|---|---|
| `GET /packaging/{packagingYear}/producer-material-totals-by-submitter` | Every approved submission for the year, grouped by submitter, with each producer's material totals. Not paged. Requires the `read` scope |
| `GET /packaging/{packagingYear}/submitter-organisation/{submitterOrganisationId}/producer-material-totals` | The producers one submitter reported for: itself for a direct registrant, its members for a compliance scheme. Requires the `read` scope |
| `GET /health` | Whether the service is running |
| `GET /health/db` | Whether the service can reach Postgres |
| `GET /describe` | The service name. Requires authentication, see [Service-to-service authentication](#service-to-service-authentication) |
| `GET /swagger`, `GET /openapi/v1.json`, `GET /openapi/unpublished.json` | The API documentation, where Swagger is turned on. See [The OpenAPI contract for frontends](#the-openapi-contract-for-frontends) |

Both packaging endpoints return their results under `items`, which is empty when there is nothing for the year or for
that submitter. The submitter endpoint's `404` response is declared but not currently used: epr-common-data-api only
knows about organisations that submitted, so there is no way yet to tell "this organisation doesn't exist" apart from
"this organisation exists but has nothing approved this year" - both return `200` with empty `items`. Flagged as an
open gap in the SUB-410 plan. For a compliance scheme, `submitterOrganisationId` is the scheme's ID, not the
organisation ID of the company that runs it. Each producer carries its packaging in whole kilograms per material, and
its `events`: every time it joined or left during the year, oldest first.

```json
"events": [
  { "code": 1, "action": "Joined", "date": "2025-03-03" },
  { "code": 13, "action": "Left", "date": "2025-07-14" }
]
```

`code` is numbered as in the
[GOV.UK registration file guidance](https://www.gov.uk/guidance/register-for-epr-for-packaging-create-your-registration-file),
and `action` (`Joined` or `Left`) is worked out from it. `events` is `[]` when the producer did neither.

`StubApprovedSubmissionsProvider` still carries this example data for year `2024`, with two submitters, and the
existing endpoint tests still run against it (see [Testing](#testing)), but it is no longer what the running service
serves - see [Running locally](#running-locally).

| Submitter | `submitterOrganisationId` |
|---|---|
| A direct registrant | `11111111-1111-4111-8111-111111111111` |
| A compliance scheme with four members: one with no changes, one joining, one leaving, and one joining, leaving and rejoining | `aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa` |

## Running locally

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), Docker, and
[epr-common-data-api](https://github.com/DEFRA/epr-common-data-api) running locally (its own README covers that) -
`appsettings.Development.json` points `CommonDataApi:BaseUrl` at `https://localhost:5001`. Without it running, the
packaging endpoints return a `500`.

1. Start Postgres:

   ```bash
   docker compose up -d postgres
   ```

2. Create the tables. This applies `changelog/` and then exits:

   ```bash
   docker compose up liquibase
   ```

3. Run the service:

   ```bash
   dotnet run --project WasteSubmitRegPackagingApi
   ```

4. Check it is working:

   - http://localhost:8085/health should say `Healthy`
   - http://localhost:8085/health/db should say `Healthy` (it says `Unhealthy` if Postgres is not running)
   - http://localhost:8085/swagger shows the endpoints
   - http://localhost:8085/packaging/2024/producer-material-totals-by-submitter returns real data from epr-common-data-api

`dotnet run` uses the launch profile in `Properties/launchSettings.json`, which listens on port 8085 and loads
`appsettings.Development.json`.

### Running everything in Docker

```bash
docker compose up --build -d
```

This builds the service's image and starts it on port 8085 with everything in [compose.yml](compose.yml). The image runs
the tests while it builds. It runs with production settings, so Swagger is off; use `dotnet run` when you want Swagger.
Stop anything else on port 8085 first.

## Configuration

Settings come from three places, each overriding the one before:

| Where | Used for |
|---|---|
| `appsettings.json` | Defaults for CDP, such as the database name and user |
| `appsettings.Development.json` | Local overrides, such as a local Postgres with no password and Swagger on |
| [cdp-app-config](https://github.com/DEFRA/cdp-app-config) `services/waste-submit-reg-packaging-api/<env>/` | Per-environment values in CDP, as environment variables |

Environment variables use `__` for nesting, so `Postgres__Host` sets `Postgres:Host`.

| Setting | What it does | CDP value |
|---|---|---|
| `Postgres__Host` | The database cluster's writer endpoint. **Required**: the service will not start without it | Set per environment in cdp-app-config |
| `Postgres__Port`, `Postgres__Database`, `Postgres__Username` | Where to connect | `5432` and `waste_submit_reg_packaging_api`, from `appsettings.json` |
| `Postgres__UseIamAuthentication` | Sign in with an IAM token instead of a password | `true` |
| `Postgres__Password` | Local databases only. Ignored when IAM is on | Not set |
| `Postgres__SslMode` | TLS mode | `VerifyFull` |
| `Postgres__ConnectTimeoutSeconds`, `Postgres__CommandTimeoutSeconds` | How long to wait to open a connection, and how long one query may run | `15` and `30` (Npgsql's defaults), from `appsettings.json` |
| `Swagger__Enabled` | Serve Swagger and the OpenAPI document | `true` in dev and test only |
| `CommonDataApi__BaseUrl` | epr-common-data-api's base address. **Required**: the service will not start without it | Set per environment in cdp-app-config, once the cross-platform networking (Squid ACL, auth) is in place |
| `CommonDataApi__TotalRequestTimeout__Timeout`, `CommonDataApi__AttemptTimeout__Timeout`, `CommonDataApi__Retry__*` | Resilience for calls to epr-common-data-api, the same pipeline Manage Obligations uses: an overall timeout, retries, and a timeout per attempt | `00:06:10` overall, `00:03:00` per attempt, 1 retry with exponential backoff, from `appsettings.json`. See [Timeouts](#timeouts) |
| `PackagingTestData__DeleteEnabled` | Turns on the test-only delete. See [Deleting test submissions](#deleting-test-submissions) | `true` in dev, test and perf-test only. **Never set in prod** |
| `PackagingTestData__WasteOrganisationsBaseUrl` | Where the test-only delete looks organisations up: waste-submit-stubs, ending in `/waste-organisations` | Where `DeleteEnabled` is `true` |

A change in cdp-app-config does nothing until the service is redeployed from the CDP Portal.

### Deleting test submissions

`DELETE /admin/packaging/submissions/{referenceNumber}` deletes every packaging submission of a test organisation, for
every period, so a test can start with none. It is for testers and the journey tests, needs the `write` scope, and
is in neither OpenAPI document.

| Answer | When |
|---|---|
| `200` `{ "deletedSubmissions": 2 }` | The organisation was found. `0` if it had none. A submission started during the delete is kept |
| `404` `packaging.organisation_not_found` | The lookup has no organisation with that reference number |
| `404` with no body | The endpoint is off here, or the reference number is not 6 digits |
| `500` or `504` | The lookup failed or took too long. Nothing is deleted |

**It cannot be used in prod.** The route is only there when both of these are true:

- `PackagingTestData__DeleteEnabled` is `true`. It is off by default.
- `ENVIRONMENT`, CDP's name for the environment, is `local`, `dev`, `test` or `perf-test`. The list is in the code
  (`PackagingTestDataEndpoints`), so no setting can add prod to it. If it is any other value, or missing, the setting
  is ignored and an error is logged at startup.

Organisations are looked up in waste-submit-stubs, so only its test organisations can be deleted. Uploaded files stay in
S3. To use it locally, run the stub on port 8086, from its own clone:

```bash
dotnet run --project src/WasteSubmitStubs -- --urls http://localhost:8086
curl -X DELETE -u Developer:developer-pwd http://localhost:8085/admin/packaging/submissions/165282
```

### Timeouts

Every call out of the service has a timeout, as the CDP production readiness review (PRR) requires. When one runs out,
the API answers `504 Gateway Timeout` with a problem response rather than holding the caller's request open, and the
request log records the 504. Other unhandled errors stay `500`. `CommonDataApiTimeoutTest` and `PostgresTimeoutTest`
prove the timeouts fire.

The resilience pipeline's timeouts cover the wait for epr-common-data-api's response headers. `HttpClient.Timeout` is
set to the same overall timeout, so a response whose body never finishes is cut off too. Manage Obligations leaves it
infinite, which leaves that case without a timeout.

A call to epr-common-data-api gets up to 2 attempts (the first and 1 retry), each with up to 3 minutes to return its
response headers. The overall timeout is 6 minutes 10 seconds: the 2 attempts' 6 minutes, plus room for the backoff
between them (about 0.2 seconds, with jitter), so it never cuts the last attempt short. A test checks the overall
timeout stays longer than all the attempts together. To change the attempt timeout or the number of retries, change
the overall timeout with it.

These are longer than CDP's 60 second limit between services on purpose (SUB-491). epr-common-data-api can take up to
2 minutes in tst, so a caller such as Manage Obligations is cut off before the answer arrives. The call is not tied to
the caller's request: it carries on, and its answer is cached (see [Caching](#caching)), so a later retry is answered
from the cache. With 60 seconds per attempt a 2 minute call would be stopped every time and nothing would be cached.
3 minutes stays under the roughly 230 second limit Azure App Service puts on epr-common-data-api's requests, and one
retry puts at most two long queries on Synapse.

### Caching

The epr-common-data-api client caches GET responses as epr-common-data-api's cache headers say (SUB-491), using
[Meziantou.Framework.Http.Caching](https://www.nuget.org/packages/Meziantou.Framework.Http.Caching), registered by
`AddHttpCaching`. epr-common-data-api decides how stale its answers may be: it sends `max-age=3600` on the
approved-submissions routes, as Synapse refreshes hourly. A response with no `max-age`, or with `no-store` or
`private`, is not kept, and neither is an error, even one sent with a `max-age`. Once an answer is stale, the cache
revalidates it with its `ETag` or `Last-Modified` if it has one, so epr-common-data-api can answer `304 Not Modified`.

- The call to epr-common-data-api is never cancelled when the caller gives up: the provider gives it no cancellation
  token and only stops waiting. It finishes and its answer is cached for the caller's retry. The client's timeouts
  still end it.
- Callers that ask for the same URL while a call is running wait for that call rather than starting another. So a
  retry that arrives before the call finishes can be cut off too: for a 2 minute call and a caller that retries
  straight away, it is the third attempt that is answered from the cache. IHttpClientFactory replaces the client's
  handlers every 2 minutes, and a caller that arrives after that starts its own call; the cache itself is kept.
- The cache is in memory and per instance. A retry that reaches another instance of this service starts its own call,
  so with more than one instance a caller may need more retries before one is answered from the cache.
- A response over 64 MB is not kept, and the cache holds at most 256 MB, dropping the least recently used answers
  first.

`CommonDataApiCacheTest` proves these through the app, against a stand-in for epr-common-data-api.

A caller of this API that gives up sooner gets no 504; the request log records it as 499.

## Postgres

The service has an Aurora PostgreSQL cluster (PostgreSQL 16) in every CDP environment, and connects to it with Npgsql.
CDP's guide is [Relational Databases on CDP](https://portal.cdp-int.defra.cloud/documentation/how-to/relational-databases.md).

### Postgres locally

`docker compose up -d liquibase` starts PostgreSQL 16 on port 5432 with the same database and user names as CDP, then
applies `changelog/` as the DDL user. It needs no password. `appsettings.Development.json` points the service at it, as
the DML-only user. `compose/postgres/init.sql` creates both users, but only on an empty volume: run
`docker compose down -v` once if you started Postgres before this change.

- **After pulling new changesets:** run `docker compose up liquibase` again.
- **Looking at the data.** Connect a database tool to `localhost:5432`, database `waste_submit_reg_packaging_api`,
  user `postgres`, no password. Or list the tables with:

  ```bash
  docker compose exec postgres psql -U postgres -d waste_submit_reg_packaging_api -c "\dt"
  ```

- **Starting again with an empty database:**

  ```bash
  docker compose down -v
  docker compose up -d postgres
  docker compose up liquibase
  ```

  Do this too if Liquibase stops with a checksum error: a changeset you had already applied was edited on a branch
  before it was merged.
- **Port 5432 must be free.** A Postgres installed on your machine will clash with the container.

### Postgres in CDP

- **No password.** The service signs in with a 15-minute token from its IAM role, and fetches a new one every 10 minutes.
- **Two users.** The service uses `waste_submit_reg_packaging_api`, which can read and write data. Schema changes use
  `waste_submit_reg_packaging_api_ddl`. Tables are created by the Liquibase changelog in `changelog/` (see
  [Schema changes in CDP](#schema-changes-in-cdp)).
- **TLS.** `VerifyFull` checks the database's certificate against the RDS root certificates CDP supplies in
  `TRUSTSTORE_RDS_ROOT_CA`. If that ever fails, `Postgres__SslMode=Require` keeps the connection encrypted without
  checking the certificate.
- **Looking at the data.** Open a Terminal for the service in the CDP Portal and run `psql`, or
  `psql -U waste_submit_reg_packaging_api_ddl` for schema changes.

### Schema changes in CDP

The service never changes its own schema. A changeset reaches a CDP database in two steps:

1. **Publish.** `publish.yml` publishes `changelog/` on every push to main, with the same version as the service
   build, but only when the changelog has changed. Published versions can't be overwritten. To publish without a
   build (or the first time), run **Publish DB Schema** (`publish-db-schema.yml`) from the GitHub Actions tab.
2. **Apply.** In the CDP Portal, open [Apply Changelog](https://portal.cdp-int.defra.cloud/apply-changelog) (or **Apply**
   under *Database Changelogs* on the service's page), then pick the changelog version and the environment. The page
   shows what each environment already has. Liquibase runs as the DDL user, and the run's logs are in OpenSearch
   (index `cdp-codebuild`).

Every pull request runs **Check Liquibase Schema** (`check-schema.yml`). On a throwaway Postgres 16 with CDP's two
users, it validates the changelog, applies main's changelog and then the branch's on top (so editing a changeset main
already has fails, with a checksum error), and checks the app user can't create tables.

**Fix forward.** CDP doesn't roll back changesets. To undo or correct a change, add a new changeset; never edit or
delete one that has been merged. Changesets don't need a `<rollback>`. CDP sets `$ENV`, so a changeset can be limited to
some environments with `context="dev"` or `context="!prod"`. Details are in CDP's
[relational databases guide](https://portal.cdp-int.defra.cloud/documentation/how-to/relational-databases.md).

## Health checks

| Endpoint | Checks | Used by |
|---|---|---|
| `/health` | The service is running | CDP, to decide whether the container is alive |
| `/health/db` | A `SELECT 1` against Postgres | Us, to prove the database connection works |

`/health` leaves the database out on purpose. CDP restarts the container whenever `/health` fails, and a database blip
should not do that.

Neither health check ever requires authentication, whatever `Authorization` header is sent.

## Metrics

Every request is recorded as three CloudWatch custom metrics. The custom Grafana dashboard, `waste-submit-reg-packaging-api (custom)`, charts them. The names and tags match Manage Obligations (`waste-obligations`), so its dashboard panels work here too.

| Metric | Type | Recorded |
|---|---|---|
| `RequestReceived` | count | once per request |
| `RequestDuration` | milliseconds | once per request |
| `RequestFaulted` | count | when a request throws, including exceptions the error handler turns into a problem response |

- **Tags:**
  - `Service`
  - `RequestPath`: the route pattern, or `unknown` for unmatched URLs
  - `HttpMethod`: one of GET, HEAD, POST, PUT, PATCH, DELETE and OPTIONS, or `OTHER`
  - `StatusCode`: the status the caller got, such as 500 for an error or 504 for a timeout (see [Timeouts](#timeouts)). A caller that gives up first is recorded as 499 and isn't a fault.
  - `ExceptionType`: on `RequestFaulted` only
- **How they reach CloudWatch:** the metrics are written as AWS Embedded Metric Format (EMF) log lines.
- **Settings:**
  - On CDP, the platform sets `AWS_EMF_NAMESPACE` to the service name.
  - `AWS_EMF_ENABLED=false` turns export off. The tests do this.
  - Locally, `AWS_EMF_ENVIRONMENT=Local` prints the EMF lines to stdout. Both the launch profile and `compose.yml` set it.
  - With export on but no namespace, the app won't start.

## Service-to-service authentication

Callers authenticate with an API key, following the pattern used by the Manage Obligations service
([DEFRA/waste-obligations](https://github.com/DEFRA/waste-obligations)). CDP lists shared-secret
Basic auth as a supported option in its
[service-to-service auth guide](https://github.com/DEFRA/cdp-documentation/blob/main/how-to/service-to-service-auth.md).

The key is sent as HTTP Basic credentials: `Authorization: Basic base64(clientId:secret)`. Each
client is an entry in the `Acl:Clients` access control list:

| Setting | Where it lives | Example |
|---|---|---|
| `Acl__Clients__{clientId}__Type` | CDP app config | `ApiKey` |
| `Acl__Clients__{clientId}__Scopes__0` | CDP app config | `read` |
| `Acl__Clients__{clientId}__Secret` | **CDP secrets** (portal) | never in config or source |

The packaging submit frontend (waste-submit-reg-packaging-fe) calls as client `WasteSubmitRegPackagingFrontend`. Its `Type` and `Scopes` are in the service's `defaults.env` in CDP app config, as they are the same in every environment.

Endpoints opt in with `.RequireAuthorization(PolicyNames.Read)`, as in Manage Obligations, so a
client's scopes decide what it can call. Every endpoint except the health checks and the OpenAPI documents requires
`read` or `write`, and `EndpointConventionsTest` fails the build if one is mapped without a policy.
Client ids are matched case-insensitively and secrets are compared in constant time. Every client is validated at
startup: it must be an `ApiKey` client with a secret and known scopes. The scopes are `read`, for queries, and
`write`, for commands such as starting a packaging file upload. The outcomes are:

- no credentials, or wrong credentials: `401`, with a `WWW-Authenticate: Basic` challenge
- a known client without the scope: `403`, for example a `read`-only client starting a file upload

There is deliberately no fallback policy.

**`GET /describe`** is a no-op that returns `{ "service": "waste-submit-reg-packaging-api" }` to an authenticated
caller. Use it to prove a caller's credentials work end to end.

**The health checks never require authentication.** CDP polls them, and an auth failure would mark
the service unhealthy. They are mapped with `.AllowAnonymous()`, and `EndpointConventionsTest`
fails the build if that changes or a fallback policy is added.

Locally, `appsettings.Development.json` (for `dotnet run`) and `compose.yml` (for Docker Compose) define a `Developer` client:

```bash
curl -i http://localhost:8085/describe                                # 401
curl -i -u Developer:developer-pwd http://localhost:8085/describe     # 200
curl -i http://localhost:8085/health                                  # 200, no auth needed
```

## Swagger

Swagger shows every endpoint, its parameters and its response shapes, and lets you call it from the browser.

### Swagger locally

1. Run the service (see [Running locally](#running-locally)).
2. Open http://localhost:8085/swagger.
3. Pick an endpoint, choose **Try it out**, fill in the parameters and choose **Execute**. Use year `2024` and the
   organisation IDs under [Endpoints](#endpoints).

The page has two OpenAPI documents (pick one at the top right):

| Document | URL | What's in it |
|---|---|---|
| **v1** | http://localhost:8085/openapi/v1.json | The published endpoints: the contract. Frontends generate their clients from this one. |
| **unpublished** | http://localhost:8085/openapi/unpublished.json | Endpoints that aren't published yet, including the sample registration and regulator endpoints, and the packaging submission endpoints after the file upload. They may change, so don't generate from it. |

### Publishing an endpoint

Publishing decides whether an endpoint is in the v1 document, the contract that's merged and that frontends build
against, and whether it can be called once deployed.

- **To keep an endpoint unpublished**, add `.Unpublished()` to it or to its route group:

  ```csharp
  group.MapGet("/packaging/{id}/summary", GetSummary)
      .WithName("GetPackagingSummary")
      .Unpublished();
  ```

  `.AsSample(...)` makes a whole group unpublished and also marks it "(sample)".
- **To publish it**, remove `.Unpublished()` (or `.AsSample(...)`). The endpoint then appears in the v1 contract, the
  snapshot test fails, and accepting the new snapshot makes the change visible in the pull request.

**Publishing an endpoint is a formal step, not just a code change.** Once an endpoint is in the v1 contract, a frontend
can build on it and production traffic can reach it. So before the pull request that publishes it is merged:

- **Performance:** the endpoint must be performance tested as part of the wider performance-testing process: a CDP
  Performance Test Suite run in the perf-test environment, with realistic data volumes.
- **The contract:** it must be agreed with the teams that will call it, because changing it later breaks their
  generated clients.

Unpublished endpoints can only be called where `UnpublishedEndpoints:Enabled` is true: locally
(`appsettings.Development.json` and `compose.yml`). Everywhere else they're a 404 and Swagger doesn't list the
unpublished document. To try them in a deployed environment, for example dev, set `UnpublishedEndpoints__Enabled=true`
for it in cdp-app-config.

### The OpenAPI contract for frontends

Every build writes the documents to `WasteSubmitRegPackagingApi/openapi.json` (v1) and `openapi_unpublished.json`. They
aren't committed. Instead:

- **The approved v1 contract is committed** as
  `WasteSubmitRegPackagingApi.Test/ContractTests/OpenApiTest.The_v1_document_matches_the_approved_contract.verified.json`.
  A test fails when the API changes it, so every change to the contract shows up in the pull request. To accept a
  change, replace the `.verified.json` with the `.received.json` the failing run writes.
- **Each pull request build** lints `openapi.json` with Vacuum and attaches it as the `openapi.json` artifact.
- **For whatever is deployed**, fetch `/openapi/v1.json` from dev or test (below).

To call the API, a frontend needs its own ACL client: `Type: ApiKey` and its `Scopes` (`read`, plus `write` for
commands) under `Acl:Clients:{clientId}` in cdp-app-config, and the secret in CDP secrets as
`Acl__Clients__{clientId}__Secret`. It sends `Authorization: Basic base64(clientId:secret)`. `Developer` is only the
local client. Endpoints that act for a user also take the `X-User-*` headers listed in the document.

### Swagger in CDP

Swagger is on wherever cdp-app-config sets `Swagger__Enabled=true` (dev and test), and off everywhere else, including prod.

From a laptop, a protected-zone service can only be reached through the
[developer API key route](https://portal.cdp-int.defra.cloud/documentation/how-to/developer-api-key.md). Every request
needs an `x-api-key` header, which a browser will not send, so use the OpenAPI document rather than the page. With the
AWS OpenVPN connected and a Developer API key from your CDP Portal profile:

```bash
curl -H "x-api-key: $CDP_API_KEY" \
  https://ephemeral-protected.api.dev.cdp-int.defra.cloud/waste-submit-reg-packaging-api/openapi/v1.json \
  -o waste-submit-reg-packaging-api.openapi.json
```

That file is the contract for whatever is deployed. Import it into Postman (**Import**, then the file) or any OpenAPI
tool, or send it to a team that will call the API.

## Postman

[postman/Waste Submit Reg Packaging API.postman_collection.json](postman/Waste Submit Reg Packaging API.postman_collection.json)
covers every published endpoint: both health checks, both packaging endpoints (including the empty and 404 cases), the
packaging submission periods endpoints (including their 400 and 404 cases), the API documentation, and (locally only)
`GET /describe` with and without credentials. It has three folders with tests on every request.

It also covers the test-only delete (see [Deleting test submissions](#deleting-test-submissions)), in
**7. Delete test submissions**. That deletes everything one test organisation has: DEV9 Direct Producer (`147521`)
locally and in dev, TST1 Direct Producer (`346546`) in test. No test user signs in as either. Locally it needs
waste-submit-stubs running.

No pipeline runs the collection. Its producer material totals cases also run in waste-submit-journey-tests' API checks,
against dev and test, so add any new case for those endpoints there too.

| Folder | Calls | Before you run it |
|---|---|---|
| **1. Local** | The service on your machine | Start Postgres and the service (see [Running locally](#running-locally)) |
| **2. CDP dev** | The service deployed in CDP dev | Connect the AWS OpenVPN, and put a Developer API key for dev from your [CDP Portal profile](https://portal.cdp-int.defra.cloud/user-profile) in the `cdpApiKey` collection variable, in the **Current value** column |
| **3. CDP test** | The service deployed in CDP test (read-only, apart from the test submission delete: no file uploads) | Put a Developer API key for test in `cdpTestApiKey`, and a client the service accepts in test in `cdpTestClientId` and `cdpTestClientSecret`, all in the **Current value** column. This folder signs in with its own Basic auth, not the collection's |

Import the collection into Postman, then right-click a folder and choose **Run folder** to run every test. If
`cdpApiKey` is empty, or the gateway rejects it, the dev requests say so. A `403` means the gateway rejected the API
key; a `401` means the service rejected the client ID and secret.

The one-submitter requests use real example submitters for 2025: dev9 IDs for **1. Local** and **2. CDP dev**, and
TST1 IDs for **3. CDP test**. They cover a direct registrant, a compliance scheme, a holding company, a joiner or
leaver, and a scheme member asked for by its own ID (which returns nothing: a member is a producer, not a submitter).
Each one also checks its answer matches that submitter in **All approved submissions**, so run the folder in order.

You will also need to setup the Authorization with basic auth using a username and password.

To run them from the command line:

```bash
npx newman run postman/Waste Submit Reg Packaging API.postman_collection.json --folder "1. Local"
npx newman run postman/Waste Submit Reg Packaging API.postman_collection.json --folder "2. CDP dev" --env-var cdpApiKey=<your key>
npx newman run postman/Waste Submit Reg Packaging API.postman_collection.json --folder "3. CDP test" --env-var cdpTestApiKey=<your key> --env-var cdpTestClientId=<client id> --env-var cdpTestClientSecret=<client secret>
```

## Testing

```bash
dotnet test
```

The test project is foldered by type of test, then by module. When writing tests, prefer that the _service is tested as a whole_ (service tests), therefore giving confidence that it works. Unit tests should largely be unnecessary as they will duplicate code paths already tested by service tests.

| Folder | What it holds | Needs Docker |
|---|---|---|
| `ArchitectureTests/` | Module boundaries and endpoint conventions | No |
| `UnitTests/` | Complex algorithms and aggregate roots if necessary | No |
| `ServiceTests/` | The service running on a throwaway Postgres built from the Liquibase changelog, with the real handlers and the seeded data. `XxxEndpointsTest`: the app started in memory and called over HTTP, including business rules and database interactions | Yes |
| | `XxxDatabaseTest`: Any database interactions not able to be tested via EndpointsTest | Yes |
| `ContractTests/` | The v1 OpenAPI snapshot | No |
| `Support/` | Shared factories, fixtures and test data | |

Without Docker, the tests that need it are skipped rather than failed, which is what happens inside the Docker image
build. In GitHub Actions (`CI=true`) they fail instead, so a pull request can't pass with the database tests unrun.
To run one type, filter on its namespace: `dotnet test --filter "FullyQualifiedName~.Test.UnitTests."`.

Where a new test goes is in [CLAUDE.md](CLAUDE.md), "Testing". Checks against a deployed environment are not here:
they are in waste-submit-journey-tests and waste-submit-performance-tests.

### Security scan (OWASP ZAP)

[zap-api-scan.yml](.github/workflows/zap-api-scan.yml) scans this API's v1 OpenAPI document with
[OWASP ZAP](https://www.zaproxy.org/), the dynamic security testing (DAST) the EPR Test Strategy names, against this
commit's build in Docker Compose on the runner. Never a CDP environment.

| When | Scan |
|---|---|
| Every pull request to `main` | Passive: ZAP sends a request to each operation and checks the answers |
| Nightly on `main` (02:30 UTC), and by hand on any branch (**Run workflow** on the Actions tab) | Passive, then ZAP's active scan (API-Minimal policy), which attacks each operation |

The stack is [compose.yml](compose.yml) with [compose.zap.yml](compose.zap.yml): HTTPS in front of the API
([compose/zap/Caddyfile](compose/zap/Caddyfile)), which ZAP scans, as CDP serves the API over HTTPS; Swagger on, the
unpublished endpoints off, [waste-submit-stubs](https://github.com/DEFRA/waste-submit-stubs) in place of epr-common-data-api, the S3
emulator for uploaded files, and `ZapScanner`, an API key client that exists only there. The scan itself is
waste-submit-journey-tests' `run-api-scan` action ([its README, API scan](https://github.com/DEFRA/waste-submit-journey-tests#api-scan)).
It fails on:

- any High or Medium alert not accepted in waste-submit-journey-tests' `test/support/zap-api-accepted-alerts.js`;
- a v1 operation that got no response other than 401, or a run with no 2xx at all, so a scan that never authenticated
  can't pass.

ZAP's HTML report and `zap-alerts.json` are on the run as the `zap-api-report-<profile>` artifact, pass or fail, with
the stack's logs as `zap-api-scan-compose-logs`. A new published endpoint is scanned as soon as it's in the v1
document; if it needs data to answer anything but 404, add that to the scan's setup in waste-submit-journey-tests
(`test/support/zap-api-setup.js`).

### Performance Testing

There is a performance test suite for this API located here:
[waste-submit-performance-tests](https://github.com/DEFRA/waste-submit-performance-tests)

This can be run within the CDP portal from here against the perf-test environment:
[CDP waste-submit-performance-tests](https://portal.cdp-int.defra.cloud/test-suites/waste-submit-performance-tests)


## AI code review

`npm run review` asks an AI agent to review your branch against `main` (plus any uncommitted work), following the skill
in [.agents/skills/pr-review](.agents/skills/pr-review/SKILL.md). It also fetches the branch's Jira story and checks the
change against its acceptance criteria.

```bash
npm run review                         # this branch vs origin/main + uncommitted work
npm run review -- origin/main...HEAD   # a specific git range
JIRA_ISSUE=SUB-476 npm run review      # use a different Jira ticket
```

There is nothing to install first: `package.json` only holds this script. `sh scripts/pr-review.sh` does the same
without npm, taking the same arguments.

It needs Node.js on your `PATH`, to read the Jira response and Claude's output. On Windows, run it from Git Bash or
WSL: the script needs `sh`, which cmd and PowerShell don't have.

It exits `0` with no Blocking findings, `1` with Blocking findings and `2` if the review did not run. You can also ask
an agent directly, e.g. `/pr-review` in Claude Code.

### Choosing the agent

By default the first of `claude`, `codex` or `gemini` on your `PATH` is used. To pick one, or use another agent CLI:

| Variable | Example | Purpose |
|---|---|---|
| `PR_REVIEW_AGENT` | `codex` | `claude`, `codex` or `gemini` |
| `PR_REVIEW_CMD` | `my-agent run --read-only` | Any command; the prompt is passed as its last arg |

### Jira

The Jira ticket is taken from the branch name, e.g. `SUB-476-sonarcloud` → `SUB-476` (falling back to the commit
messages). The story is read from the ticket's description. If the variables below are not set, or Jira cannot be
reached, the review runs without the story.

| Variable | Required | Purpose |
|---|---|---|
| `JIRA_BASE_URL` | Yes | `https://api.atlassian.com/ex/jira/<cloudId>` — see below |
| `JIRA_API_TOKEN` | Yes | Your [Jira API token](https://id.atlassian.com/manage-profile/security/api-tokens) |
| `JIRA_EMAIL` | Cloud | Your Jira account email (leave unset for a Data Center personal access token) |
| `JIRA_EXTRA_FIELDS` | No | Extra fields to include, e.g. `customfield_10100` |
| `JIRA_PROJECT` | No | Ticket prefix to look for in the branch name (default `SUB`) |

#### Creating the API token

The review only reads tickets, so give the token read access and nothing else:

1. Go to [Atlassian API tokens](https://id.atlassian.com/manage-profile/security/api-tokens) and choose **Create API
   token with scopes**.
2. Name it (e.g. `pr-review`) and pick an expiry.
3. Choose the **Jira** app.
4. Select the single scope **`read:jira-work`** (read issues and their fields). Do not add any `write:` or `manage:`
   scopes.
5. Create the token and copy it — it is only shown once.

A scoped token only works through Atlassian's API gateway, not your site's own URL (that returns `401`). Find your
site's cloud ID:

```bash
curl -s https://<site>.atlassian.net/_edge/tenant_info
# {"cloudId":"abcd1234-..."}
```

and use `https://api.atlassian.com/ex/jira/<cloudId>` as `JIRA_BASE_URL`.

> A token made with plain **Create API token** (no scopes) works against `https://<site>.atlassian.net` directly, but
> has your account's full access, including write — prefer the scoped token.

#### Setting the variables

Set them in your shell profile (e.g. `~/.zshrc`), never in a committed file. On macOS you can keep the token in the
Keychain rather than in plain text:

```bash
security add-generic-password -a "$USER" -s jira-api-token -w '<your token>'
```

```bash
# ~/.zshrc
export JIRA_BASE_URL=https://api.atlassian.com/ex/jira/<cloudId>
export JIRA_EMAIL=you@example.com
export JIRA_API_TOKEN=$(security find-generic-password -s jira-api-token -w)
```

Open a new terminal, then check the connection:

```bash
sh scripts/pr-review-jira.sh SUB-476
```

### Troubleshooting

- Getting OAuth errors after the Jira integration runs: ensure your terminal is logged in to your LLM

## CI/CD

Builds run in GitHub Actions, and deployments happen in the [CDP Portal](https://portal.cdp-int.defra.cloud).

1. **Pull request to `main`.** [check-pull-request.yml](.github/workflows/check-pull-request.yml) runs `dotnet test`,
   [check-schema.yml](.github/workflows/check-schema.yml) checks the Liquibase changelog against Postgres, and
   [zap-api-scan.yml](.github/workflows/zap-api-scan.yml) runs ZAP's passive scan of the API
   ([Security scan](#security-scan-owasp-zap)). The same workflow runs the active scan nightly on `main`.
2. **Merge to `main`.** [publish.yml](.github/workflows/publish.yml) runs CDP's build action. It builds the Docker image
   (which runs the tests again), tags the commit with a new version and pushes the image to CDP. Each merge bumps the
   minor version, for example `0.2.0` to `0.3.0`. Put `#major` or `#patch` in a commit message to bump that part
   instead. The build action also publishes the image to DEFRA's public Docker Hub unless `push-dockerhub: false` is set.
   The same job publishes the Liquibase changelog, if it changed, ready to apply from the Portal (see
   [Schema changes in CDP](#schema-changes-in-cdp)).
3. **Deploy.** In the CDP Portal, choose **Deploy Service**, then the version and environment. Each version is built
   once, so promoting means deploying the same version to the next environment.
   - The service page's **Automations** tab can deploy every new version to dev, test or perf-test automatically.
   - Production is always deployed by hand. CDP does not allow automatic deployments to prod.
   - The same tab's **Test Runs** runs a test suite after each deployment. Add `waste-submit-journey-tests` there with
     Profile `api`: it then checks that every published endpoint of the deployed API answers, without running the
     frontend journeys.
4. **Hotfix.** If prod needs a fix but `main` has moved on, [publish-hotfix.yml](.github/workflows/publish-hotfix.yml)
   builds a patch of an older version from a branch. See CDP's
   [Hotfix Builds](https://portal.cdp-int.defra.cloud/documentation/how-to/hotfix-builds.md) guide.

Not set up yet:

- **SonarCloud.** [sonarcloud.yml](.github/workflows/sonarcloud.yml) exists, but the jobs that call it are commented out
  in both workflows. It needs a SonarCloud project and a `SONAR_TOKEN` repository secret.
- **Dependabot.** Rename [.github/example.dependabot.yml](.github/example.dependabot.yml) to `.github/dependabot.yml` to
  turn it on.

## Project layout

| Path | Contains |
|---|---|
| `WasteSubmitRegPackaging.*/` | The modules (Registration, Packaging) and the shared kernel. See [docs/project_architecture.md](docs/project_architecture.md) |
| `changelog/` | The Liquibase changelog: one folder per module |
| `WasteSubmitRegPackagingApi/Obligations/` | The packaging endpoints, response models, the mapping from registration file codes to joiner and leaver events, and the stub data |
| `WasteSubmitRegPackagingApi/Config/` | Settings classes, validated at startup |
| `WasteSubmitRegPackagingApi/Utils/Postgres/` | The Postgres connection and its health check |
| `WasteSubmitRegPackagingApi/Utils/TrustStore.cs` | Loads the certificates CDP supplies, so TLS to Postgres works |
| `WasteSubmitRegPackagingApi/Utils/Logging/` | Logging in the format CDP requires |
| `WasteSubmitRegPackagingApi/Utils/Metrics/` | Request metrics, exported to CloudWatch for the custom dashboard |
| `WasteSubmitRegPackagingApi.Test/` | The tests, foldered by type of test (see [Testing](#testing)) |
| `postman/` | The Postman collection |
| `compose.yml`, `compose/` | Local containers |

## Not used yet

These came with the CDP template. They are left in place because we may need them, but nothing in the service uses them.

- **floci and Localstack.** These emulate AWS services such as S3 and SQS on port 4566, so code that uses them can run
  locally without a real AWS account. The `floci` container in `compose.yml` runs
  `compose/floci/start.d/10-setup-resources.sh` on start-up, but every line that would create a bucket or queue is
  commented out, so it creates nothing. `compose/aws.env` points the AWS SDK at it with dummy credentials.
  `compose/start-localstack.sh` is the older Localstack version of the same script.
- **Redis.** The `redis` container in `compose.yml` is only used by the commented-out frontend example in the same file.
  CDP only gives Redis to frontend services, so this API cannot use it in CDP.
- **Audit logging.** `Utils/Auditing/` is wired into the logging setup: anything logged with `logger.Audit(...)` goes to a
  separate audit stream. Nothing calls it yet.

## Licence

Open Government Licence v3. See [LICENSE](LICENSE).

### About the licence

The Open Government Licence (OGL) was developed by the Controller of Her Majesty's Stationery Office (HMSO) to enable
information providers in the public sector to license the use and re-use of their information under a common open
licence.

It is designed to encourage use and re-use of information freely and flexibly, with only a few conditions.
