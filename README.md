# Discover Jesus Backend

A .NET 10 minimal API for serving and managing dynamic page definitions, reusable
components, data bindings, and action definitions. SQL Server is used for
persistence; EF Core migrations create and evolve the database schema.

## Configure and run

Set `ConnectionStrings__DefaultConnection` to a SQL Server connection string, then
apply migrations and run the API:

```sh
export ConnectionStrings__DefaultConnection='Server=localhost;Database=DiscoverJesus;User Id=sa;Password=<your-password>;TrustServerCertificate=True'
dotnet tool restore
dotnet ef database update
dotnet run
```

In the `Development` environment, Swagger UI is available at `/swagger`
and the live OpenAPI document is at `/swagger/v1/swagger.json`. Neither
is served in other environments. To enable them locally, run
`ASPNETCORE_ENVIRONMENT=Development dotnet run`. The checked-in snapshot is
[api/openapi.json](api/openapi.json).

Successful response DTOs explicitly list every serialized property as required
in OpenAPI, including `false`, zero, empty collections, and opaque JSON values.
[ResponseSchemaFilter](Contracts/ResponseSchemaFilter.cs) is limited to the
named output DTOs; it does not change request validation, error responses, or
JSON serialization settings. Contract tests check these required fields against
the application's HTTP JSON serializer. `/health` documents its existing
`{ "status": "healthy" }` response through a named DTO.

Request constraints are documented by
[RequestSchemaFilter](Contracts/RequestSchemaFilter.cs) and enforced by the
endpoint and content-service validators. Legacy management component types are
limited to the modern component types plus the explicitly mapped legacy types;
component props, binding configs, and action configs must be JSON objects, but
their internal legacy properties remain opaque. Modern page and reusable
component drafts reject malformed shapes while allowing incomplete role fields
and unresolved destinations. Publication requires complete role-specific
fields and validates referenced components and navigation destinations.
Validation failures return actionable Problem Details errors without saving or
publishing the rejected payload.

## Author account and passkey operations (STORY-019, STORY-025)

### Site Admin work in progress

The Site Admin checkpoint was deployed to development and its grant workflow
was spot-checked. Effective permissions of the intended API database user were
checked by impersonation; the identity used by the hosted application was not
independently verified. The initial administrator was established by guarded
SQL; the bootstrap command and exceptional recovery remain unverified on the
host. After an approved migration, the existing
development database administrator can use the command to bootstrap one
enabled account that has an active passkey:

```sh
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" bootstrap-site-admin "$ACCOUNT_ID"
```

The command records the original SQL login in an audit record. It refuses to
bootstrap if a Site Admin or a prior bootstrap audit exists. This does not
define recovery or exceptional re-bootstrap; those procedures remain open.
The API login needs read access to accounts, profiles, authoring grants, and
Site Admin records, plus `EXECUTE` on `dbo.SetAuthoringGrant`, in addition to
its existing authentication and session permissions. It must not be granted
general write access to authoring grants, Site Admin records, or account audit
records for this feature. A read-only development check found that the existing
API database user already has account-audit insert permission for existing
workflows, but lacks audit update and delete and direct grant insert and delete.
After the migration, impersonation of the API user confirmed SELECT on the
Site Admin table and EXECUTE on the procedure, while direct insert and delete
on the Site Admin and author-grant tables remained denied. Hosted Site Admin
grant and revoke operations were also exercised.

The API authenticates the Site Admin and passes the account ID to the
procedure. SQL Server trusts that supplied ID: anyone able to invoke the
procedure directly using the API database identity could supply another
Site Admin's ID. Protect that identity and do not treat procedure audit
attribution as independent database authentication of the application user.
The existing audit insert permission also means that database access using the
API identity could create misleading audit entries.

The separate `AuthorAccounts` tool is for trusted operators only. It provisions
accounts without grants, changes grants, disables accounts, issues one-time
24-hour passkey enrollment invitations, and lists or revokes credentials.
Disabling an account retains its history and revokes existing sessions. A
disabled account cannot receive new grants. Each actual account or credential
change and its audit row are saved together.

After an approved deployment has applied the additive migration, set
`AuthorAccounts__ConnectionString` securely using an individually attributable
database identity, separate from the API and migration identities. Do not
use a shared login: the audit actor comes from SQL Server's original login.
The operator needs read and insert access for accounts, grants, invitations,
passkeys, sessions, and audit records; update access for accounts, invitations,
passkeys, and sessions; and delete access for grants only. Do not grant update
or delete access to audit records.

```sh
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" provision
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" grant "$ACCOUNT_ID" DraftEditor
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" revoke "$ACCOUNT_ID" DraftEditor
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" disable "$ACCOUNT_ID"
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" invite "$ACCOUNT_ID"
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" list-passkeys "$ACCOUNT_ID"
dotnet run --project Tools/AuthorAccounts -- "$DEV_SQL_SERVER" "$DEV_SQL_DATABASE" revoke-passkey "$ACCOUNT_ID" "$PASSKEY_ID"
```

Set `ACCOUNT_ID` to the UUID printed by `provision` or returned by a
self-registration. For a self-registered user, grant the existing account
instead of provisioning a second one; no invitation is needed for an existing
passkey. An account ID and unverified contact details are not proof of identity.
Establish a trusted process for identifying the intended user before granting
access. For initial development authors, the owner selected supervised
in-person registration: the operator observes registration and records the
displayed account ID, independently establishes the person's identity, and
approves the requested role before granting it. The account-to-person link
belongs in the restricted, encrypted local record. This does not establish
ownership of an existing account whose registration was not observed, or
resolve production verification or reader-account recovery.
The account service used by the operator tool has local in-memory and
disposable SQL Server test coverage for self-registered accounts; the operator
tool itself has not been validated against hosted SQL Server.
The server and database arguments must match the configured connection target. Use `Publisher` for
an explicit publisher grant. For initial development authors who lose all
passkeys, the owner selected operator-assisted recovery only after an operator
who personally knows the person verifies them in person against a prior
account-to-person record in restricted, encrypted local storage. Deny recovery
if that link cannot be established; contact details and the account ID alone are
not proof. The owner selected a macOS Disk Utility encrypted disk image for the
record. It was created and a saved Keychain credential was removed so reopening
requires a password; no real records have been added. Access controls, backup,
and key management remain to be established; do not put the record in source
control. After verification,
revoke all lost active passkeys, then issue a recovery invitation; issuance is
refused while any passkey remains active. Invitations also require an enabled
account with an authoring grant, so this does not provide reader-account
recovery. Deliver the one-time token out of band and do not put it in source
control or logs.
`list-passkeys` reports the passkey IDs needed for revocation. If an operation
does not confirm success, reconcile the account, credential, and audit records
before retrying. This process has not been validated in the hosted environment.

## Author authentication and authorization (STORY-022, STORY-025)

The API uses the pinned `Fido2` and `Fido2.AspNet` 4.3.3 packages. Configure
`WebAuthn:RPID`, `WebAuthn:RPName`, and the exact `WebAuthn:Origins` array.
In Production, exactly one `Cors:AllowedOrigins` entry is required and it
must also be explicitly listed in `WebAuthn:Origins`; credentialed CORS is
never enabled for arbitrary origins. Development defaults
are limited to the local `localhost` Studio origin. Configure the production
development RP ID as `studio-dev.onebreathpeople.com` and the origin as
`https://studio-dev.onebreathpeople.com` for the accepted development
environment. Production must use its own Studio RP ID and origin.

The local STORY-028 work also permits an explicitly configured origin whose
host is a subdomain of the RP ID, supporting the proposed shared parent-domain
direction. This does not automatically allow other subdomains, alter deployed
configuration, or establish native iOS compatibility. Additional WebAuthn
origins must be configured explicitly and validated against the RP ID; they
do not automatically become CORS origins. A native iOS origin is not yet
verified on a device. Adding a WebAuthn origin permits ceremonies from that
origin and requires security review, even when it is not allowed by CORS.

An operator invitation is single-use, expires after 24 hours, and is stored
only as a cryptographic hash. WebAuthn challenges are durable, expire after
five minutes, and are single-use. Sign-in requires discoverable credentials
and user verification. The API stores only each credential's public key,
identifier, and signature counter; revoked credentials cannot create sessions.

Successful enrollment and sign-in issue an opaque, eight-hour `__Host-`
cookie with `Secure`, `HttpOnly`, `SameSite=Lax`, and `Path=/`. Only a hash of
the session secret is stored. The server enforces a 30-minute idle timeout,
revokes sessions on sign-out, credential revocation, account disablement, and
loss of all grants, and resolves current roles from SQL Server on every
request. State-changing authenticated requests require the session-bound
`X-CSRF-Token` returned by `GET /api/auth/session`.

Authoring route groups require explicit authorization; only `/health`, the
published page reader routes, and the passkey invitation/sign-in ceremonies are
marked anonymous. Authoring reads and draft routes require `DraftEditor` or
`Publisher`; legacy page-management writes, inline component/binding/action
writes, publication, withdrawal, and deletion require `Publisher`. Editorial
publication, withdrawal, and deletion records are persisted with the change
and identify the authenticated account. The test-only identity handler is
registered only by test hosts and is not available in a running application.
Passkey invitation, sign-in, and registration ceremonies are limited to ten
requests per minute per client IP; authoring routes are limited to thirty.

## Data model

- **Registered account profiles** have a one-to-one link to an account and
  store a name, email, and mobile number without requiring those values to be
  unique. Nullable verification timestamps represent unverified contact
  channels when unset. The local model limits these fields to 256, 320, and
  64 characters, respectively, and the registration endpoints enforce those
  limits. An internal duplicate lookup uses an indexed, normalized
  mobile number to find candidates and checks all three details in application
  code. The binary lookup key contains contact data and must be protected as
  such. Contact verification is not implemented.
  The migration must be applied separately before the table exists.
- **Pages** have unique URL slugs, titles, and a publication flag.
- **Reusable components** have globally unique friendly names and stable public
  UUIDs, locale-specific drafts, and immutable, numbered published revisions.
  Management screens use friendly names; page references continue storing UUIDs.
  Migration lineage records link source and migrated revisions by transformation
  version and batch. They are internal metadata and are removed with the
  component's revision history on explicit component deletion.
- **Page content** has locale-specific drafts and immutable published revisions.
  Its `sections` can contain inline nodes or references to reusable components.
  References resolve to the latest published revision for the requested locale,
  without locale fallback, and are expanded in delivery responses with
  `sourceComponentId` provenance.
- **Components** belong to a page and have a unique page-scoped key, type, JSON
  properties, and display order.
- **Bindings** belong to a component and describe a named data source and JSON
  configuration.
- **Actions** belong to a component and describe an action type and JSON
  configuration. The API stores and serves action definitions; it does not execute
  them.

Deleting a page or component cascades to its child records. Slugs must contain
lowercase letters and digits separated by single hyphens. Component keys, binding
names, and action names are unique within their parent.

The legacy page/component CRUD API remains available and continues to return
page-owned inline components. The new page-content routes are additive; existing
inline component records are not automatically copied into `sections`.

## Registration duplicate check

`POST /api/registration/duplicate-check` is disabled by default and returns
`503` until `Registration:EnableDuplicateCheck` is explicitly enabled. When
enabled, it returns only whether the submitted name, email, and mobile all
match an account; it does not verify contact ownership or create an account.
Responses use `Cache-Control: no-store`. The endpoint has a separate limit of
10 requests per minute per direct client IP. Distributed requests and reverse
proxies can weaken this control; review further abuse controls and trusted
proxy configuration before enabling it in a hosted environment. Do not log
request bodies or lookup keys. See [Registration.http](Registration.http) for
example requests.

## Passkey self-registration (development work in progress)

`POST /api/registration/passkey/options` and `POST /api/registration/passkey`
are disabled by default; enabling them requires
`Registration:EnableSelfRegistration`. Starting checks for an existing full
profile match and returns `409`; the legacy `confirmDuplicate` field is ignored.
Completion repeats the check inside a SQL Server transaction with update and
range locks on the normalized-mobile index. This serializes competing
self-registration completions; other profile writers must follow the same
protocol for the invariant to hold. The owner reported a passing revised
concurrency test against a disposable SQL Server catalog; the change is not
deployed. The response includes a five-minute challenge, WebAuthn creation
options, and an encrypted continuation that binds the submitted details to the
ceremony. Keep the continuation in memory, send it only to this API over HTTPS,
and do not log it or request bodies. The
challenge table stores a hash of the continuation, not the pending profile or
options. After completion, it also records the account and credential hash
needed to recognize the original credential on a retry.

Completion verifies the credential, user verification, and the original
challenge before creating the account, unverified profile, and passkey
together. The consumed challenge uses optimistic concurrency. The response
does not establish an authenticated session or grant authoring privileges;
reader sign-in is not implemented. Existing author sign-in continues to
require an authoring grant. If a completion response is lost, the client can
retry the same continuation and credential while the original five-minute
challenge is valid; the API re-verifies the credential and returns the same
account without creating another. A different credential, revoked credential,
invalid continuation, or expired challenge is rejected. This retry does not
recover an outcome after expiry or app data loss. The API does not remove
expired challenge rows automatically. Although these rows contain no pending
profile details, a retention and cleanup plan and additional abuse controls
are required before broader hosted use.

The continuation relies on ASP.NET Core Data Protection. Before enabling this
in any hosted environment, configure and protect a durable, shared key ring
and application discriminator appropriate to that environment; losing or
changing keys interrupts pending registrations. Review proxy-aware rate
limits, deployment configuration, Apple associated domains, exact WebAuthn
origins, and database transactions. On 2026-12-09 the owner reported that
`SqlServerMigrationAllowsIdenticalUnverifiedProfiles` passed against an
explicitly disposable SQL Server catalog, covering the migration chain and
duplicate unverified profile storage and lookup. On 2026-12-10 the owner also
reported that `SqlServerSelfRegistrationCreatesGrantlessAccountsAndSupportsRetry`
passed against the disposable catalog, covering software-generated passkey
completion and retry. On 2026-12-11 the owner reported that
`SqlServerConcurrentCompletionAndFailedSaveRemainAtomic` passed against that
catalog, covering one coordinated two-request race and one injected save
failure and retry. This is not exhaustive concurrency or failure validation.
On 2026-12-19, the owner reported completing one physical iPhone registration
against the hosted development API. A read-only database check confirmed an
active account and passkey, with no authoring grants or session. Durable
key-ring recovery and additional hosted scenarios remain unverified.

### Local file-based Data Protection configuration

The local backend can persist Data Protection keys to a directory and encrypt
them with a PFX certificate. Outside `Development` and the test-only `Testing`
environment, enabling self-registration requires all of:

- `Registration:DataProtection:KeyRingPath`: an existing, absolute directory.
- `Registration:DataProtection:ApplicationName`: a stable application name.
- `Registration:DataProtection:CertificatePath`: an absolute PFX path.
- `Registration:DataProtection:CertificatePassword`: the PFX password.

Provide passwords through protected host configuration, not checked-in files,
command-line arguments, or logs. Environment variable names use double
underscores (for example `Registration__DataProtection__CertificatePassword`).
The certificate must have an RSA private key and be currently valid. If any
Data Protection settings are supplied, all required settings are checked even
when registration is disabled. With no settings, disabled registration retains
the framework default; `Development` and `Testing` can also use that default
when registration is enabled. Do not use the test-only exemption on a host.
This configures Data Protection for the whole application, not only
registration. Changing an existing key ring or application name can invalidate
authentication cookies and other protected data; plan and validate the
transition before applying it to an existing deployment.

Paths are checked lexically against the application content root; this does not
resolve symbolic links or verify which folders IIS serves. Independently verify
that the actual key ring and PFX are outside every served location and restrict
access to the files, password, and backups. On Windows the PFX is loaded with
an ephemeral key set; on macOS, where that flag is unsupported, the platform
default is used. Windows/IIS loading and permissions are not yet verified.

For rotation, configure each older PFX using
`Registration:DataProtection:PreviousCertificates:0:Path` and
`Registration:DataProtection:PreviousCertificates:0:Password` (increment the
index for additional certificates). New keys use the current certificate;
previous certificates may be expired but must retain their RSA private keys.
Keep the application name, key ring, and required certificates together for
restart and restoration. Local macOS tests used separate in-process hosts and
a copied key ring to check restart, restoration, and rotation; they do not prove
host backup, Windows behavior, or a server migration.

The hosting provider has proposed a certificate-protected key ring outside the
served site root, but reports account-level rather than app-pool-only
isolation. Its file access, password protection, backup, and restoration have
not been verified. A shared writable key ring also permits tampering by other
processes with write access even if key files are encrypted. The provider's
claim that a file-loaded PFX is app-only needs clarification. Do not remove
old decryption certificates solely because Data Protection keys expire:
[expired keys may still decrypt data](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/implementation/key-management?view=aspnetcore-10.0).
Retain the certificates needed by protected payloads and restorable backups,
and verify rotation and restoration before retiring them. The local file-based
implementation has not been configured or approved on the host; the proposed
database-based option has not been implemented.

### Registration database permission preflight

The previous development API permission candidate predates self-registration.
Review the actual API identity's effective permissions after the profile
migration and before enabling registration. The local service reads
`RegisteredAccountProfiles`, `AuthorWebAuthnChallenges`, and `AuthorPasskeys`;
inserts into `AuthorWebAuthnChallenges`, `AuthorAccounts`,
`RegisteredAccountProfiles`, `AuthorPasskeys`, and `AuthorAccountAudits`;
and updates `AuthorWebAuthnChallenges.ConsumedAt`, `AccountId`, `OptionsJson`,
and `Version`. In particular, the earlier candidate did not list inserts
into `AuthorAccounts` or `RegisteredAccountProfiles`, or updates to the
challenge's `AccountId` and `OptionsJson`. This source-level inventory is not
a verified or complete grant script, and the reported SQL tests did not
establish that the hosted API login can perform these operations. The proposed
database-backed Data Protection key ring would need separate permissions if
adopted. Validate the narrowly scoped permissions and real registration and
retry workflows on an approved disposable database before proposing any
development permission change; no grant or database change is authorized here.

## API

All resource endpoints are under `/api`.

| Method | Route | Description |
| --- | --- | --- |
| GET | `/pages` | List page summaries |
| GET | `/pages/by-public-id/{pageId}` | Get the same management page by public UUID, including unpublished pages |
| POST, PUT, DELETE | `/pages`, `/pages/{id}` | Create, update, or delete a page |
| GET, POST | `/pages/{pageId}/components` | List or add page components |
| GET, PUT, DELETE | `/components/{id}` | Get, update, or delete a component |
| GET, POST | `/components/{componentId}/bindings` | List or add component bindings |
| GET, PUT, DELETE | `/bindings/{id}` | Get, update, or delete a binding |
| GET, POST | `/components/{componentId}/actions` | List or add component actions |
| GET, PUT, DELETE | `/actions/{id}` | Get, update, or delete an action definition |
| GET | `/reusable-components` | List reusable components, including withdrawn entries, by friendly name |
| POST | `/reusable-components` | Create a named reusable component and initial locale draft |
| PUT | `/reusable-components/{componentId}` | Rename a reusable component |
| GET | `/reusable-components/{componentId}?locale={locale}` | Get latest published component revision |
| GET, PUT | `/reusable-components/{componentId}/draft?locale={locale}` | Read or replace a locale draft |
| POST | `/reusable-components/{componentId}/publish?locale={locale}` | Validate and publish a component revision |
| POST, DELETE | `/reusable-components/{componentId}/withdraw`, `/reusable-components/{componentId}` | Withdraw or delete an unreferenced component |
| GET | `/content/pages/{pageId}?locale={locale}` | Deliver a published page with component references expanded |
| GET, PUT | `/content/pages/{pageId}/draft?locale={locale}` | Read or replace a locale page-content draft |
| POST | `/content/pages/{pageId}/draft/from-published?locale={locale}` | Start a draft by copying the latest published sections |
| POST | `/content/pages/{pageId}/publish?locale={locale}` | Validate and publish a page-content revision |
| GET | `/health` | API availability check |
| POST | `/auth/invitations/registration-options`, `/auth/invitations/registration` | Enroll a passkey with a one-time operator invitation |
| POST | `/auth/sign-in/options`, `/auth/sign-in` | Start and complete username-less passkey sign-in |
| POST | `/registration/duplicate-check` | Check all registration details for a match when explicitly enabled |
| POST | `/registration/passkey/options`, `/registration/passkey` | Start and complete disabled-by-default passkey self-registration |
| GET, POST | `/auth/session`, `/auth/sign-out` | Read the current session/CSRF token or revoke the session |
| GET, POST, DELETE | `/auth/passkeys`, `/auth/passkeys/registration-options`, `/auth/passkeys/{passkeyId}` | List, add, or revoke an author's passkeys |

Create and update endpoints accept JSON. `props` and `config` are arbitrary JSON
values and are returned as JSON values, not escaped JSON strings. Missing resources
return `404`, duplicate slugs or parent-scoped names return `409`, and invalid
fields return `400`.

The UUID management lookup returns `PageResponse`, including inline components,
bindings, and actions. It is not localized published-content delivery, and it
does not require the page to be published. Page creation points its `Location`
header to this stable UUID lookup; mutation routes still use integer IDs, and
slugs remain editable page fields. The slug-based detail lookup has been
removed; page summaries continue to expose slugs as editable/display fields.

Reusable-component names are trimmed, limited to 200 characters, and unique
across the entire library without regard to case. Withdrawn components retain
their names and remain visible in the management list.

The new content API uses the page's public UUID as `pageId`; legacy management
routes continue using integer IDs and slugs. Component references and typed
navigation destinations are validated when drafts are saved and published.
Page delivery rechecks component and page destinations and reports an error if
a destination is no longer available. Public reader routes are explicitly
anonymous; the authorization rules for management, draft, publication, and
withdrawal routes are described in the author authentication section above.

Starting a draft from published content copies the stored section JSON as-is,
preserving reusable-component references and overrides. It returns `409` if a
draft already exists and `404` if no published revision exists for the locale.

The `20261031144756_STORY004ReusableContent` migration adds UUIDs to existing
pages and creates the localized draft/revision tables. The
`20261031174222_AddReusableComponentFriendlyNames` migration backfills friendly
names from component `exampleName` metadata when present and assigns stable
fallback names otherwise. Existing inline components and opaque legacy action
configurations are not transformed by those schema migrations. See
[ReusableContent.http](ReusableContent.http) for example requests and
[the service tests](Tests/ReusableContentServiceTests.cs) for covered lifecycle,
naming, and validation behavior.

## EPIC-003 payload migration

The dry-run mode is read-only. It loads source pages, components, and reusable
component revisions, then evaluates the approved transformation mappings in
memory:

```sh
dotnet run --project Tools/Epic003DryRun/Epic003DryRun.csproj -- --dry-run
```

Set `ConnectionStrings__DefaultConnection` to the hosted development database
before running it. This mode only executes no-tracking reads; it does not apply
EF migrations, write content or lineage rows, or print transformed payloads.
It reports blocked revisions and succeeds only when the current snapshot
matches the inventoried counts for 55 source revisions, 24 navigation targets,
12 list items, and the two NavBars with four children. NavBar children use the
latest NBButton revision per definition and locale, ordered by the original
`Components.SortOrder`; `source.componentId` is used only to recover that order
during migration. If a database snapshot is obtained through another
read-only SQL client, the same transformation can be checked without a
connection string using `--dry-run-json <snapshot-file>`; the file contains
`pages`, `components`, and `revisions` arrays with the corresponding database
columns.

The separate content-writing mode is restricted to the inventoried hosted
development database and requires an explicit invocation with a caller-provided
batch UUID:

```sh
dotnet run --project Tools/Epic003DryRun/Epic003DryRun.csproj -- \
  --apply-preproduction --batch-id <new-guid>
```

Run this only after explicit owner authorization and after the
`AddReusableComponentRevisionLineage` EF migration has been applied separately.
The tool never applies schema migrations. Before writing, it checks the exact
server and database, requires the full approved inventory counts, and reruns
the mapping preflight. It creates linked immutable revisions and lineage rows
inside one serializable transaction, preserves source rows, and uses the
migration time for new `PublishedAt` values. Retries reuse complete existing
lineage; changed inventories, mapping mismatches, and partial lineage fail
before writes. The output contains counts and identifiers, not content.

## Continuous integration

The [CI workflow](.github/workflows/ci.yml) runs on pull requests targeting
`dev` or `main` and on pushes to those branches. It builds the API and tests,
runs the tests with a SQL Server container available through
`ConnectionStrings__DefaultConnection`, fails if the EF Core model has changes
without a migration, and scans NuGet packages (including transitive ones) for
known vulnerabilities. Vulnerabilities of High or Critical severity fail the
build; lower severities are reported only. It also collects line coverage,
prints the percentage in the workflow summary, and uploads the Cobertura report
as an artifact. No coverage threshold is enforced until the platform owner
approves one. The workflow generates a throwaway database password at run time
and needs no repository secrets.

Run the same checks locally:

```sh
dotnet test DiscoverJesus.sln --collect:"XPlat Code Coverage"
dotnet tool restore
dotnet dotnet-ef migrations has-pending-model-changes --project DiscoverJesus.Api.csproj
dotnet list DiscoverJesus.Api.csproj package --vulnerable --include-transitive
dotnet list Tests/DiscoverJesus.Api.Tests.csproj package --vulnerable --include-transitive
```

The integration tests use a fresh, disposable database per test on a SQL Server
instance. To run them locally with Docker, generate a throwaway password in the
shell, start a local SQL Server container, and set its connection string:

```sh
export MSSQL_SA_PASSWORD="Aa1_$(openssl rand -hex 16)"
docker run --name discover-jesus-test-sqlserver -d -p 1433:1433 \
  -e ACCEPT_EULA=Y --env MSSQL_SA_PASSWORD \
  mcr.microsoft.com/mssql/server:2022-latest
for attempt in $(seq 1 30); do
  if docker exec discover-jesus-test-sqlserver bash -c 'exec 3<>/dev/tcp/127.0.0.1/1433' 2>/dev/null; then
    break
  fi
  sleep 2
done
export ConnectionStrings__DefaultConnection="Server=localhost,1433;Database=DiscoverJesusCi;User Id=sa;Password=$MSSQL_SA_PASSWORD;TrustServerCertificate=True"
dotnet test DiscoverJesus.sln
```

The test host ignores the configured catalog and creates uniquely named
`DiscoverJesusTest_...` databases, then drops each database when its test
finishes. It defaults to requiring the configured catalog to be exactly
`DiscoverJesusCi`, to avoid modifying a developer or production database. For
a dedicated disposable SQL Server that uses another catalog name, set
`DISCOVERJESUS_TEST_SQLSERVER_BASE_DATABASE` to that exact catalog in the same
shell as the connection string. The test still connects to `master` to create
and drop only its own uniquely named databases; the named base database is not
migrated or modified. The SQL login must have permission to create and drop
databases. Never set the override for a shared or production server. Stop and
remove the local container when finished:

```sh
docker rm -f discover-jesus-test-sqlserver
unset MSSQL_SA_PASSWORD ConnectionStrings__DefaultConnection
```

`dotnet dotnet-ef migrations has-pending-model-changes` needs
`ConnectionStrings__DefaultConnection` set to any well-formed value; it does
not connect to the database. The existing service unit tests continue using EF
Core InMemory; endpoint integration tests run through `WebApplicationFactory`
against SQL Server.

### Targeted tests in an existing empty disposable catalog

For a provider that cannot create databases through `master`, the
`SqlServerMigrationAllowsIdenticalUnverifiedProfiles`,
`SqlServerSelfRegistrationCreatesGrantlessAccountsAndSupportsRetry`,
`SqlServerConcurrentCompletionAndFailedSaveRemainAtomic`,
`SqlServerSelfRegisteredPasskeyCanSignInToStudioOnlyAfterAuthoringGrant`,
`SqlServerSelfRegisteredAuthorCanRecoverWithOperatorInvitation`, and
`SqlServerMigrationBootstrapsAndRevokesSessionsWhenGrantsChange`
tests support an opt-in existing-catalog mode. Run only one per empty catalog.
Use only a catalog dedicated to the selected test, never
an application, shared, or production database. The operator must confirm
that it is empty and that no other process uses it during the test. The login
needs database-level `VIEW DEFINITION` for the preflight, permission to acquire
an application lock, and permissions required by all migrations and test data
operations. The provider may restrict these permissions.

Set `ConnectionStrings__DefaultConnection` securely to the disposable catalog,
then set `DISCOVERJESUS_TEST_SQLSERVER_BASE_DATABASE` to its exact catalog
name and explicitly select the mode:

```sh
export DISCOVERJESUS_TEST_SQLSERVER_MODE=empty-catalog
dotnet test Tests/DiscoverJesus.Api.Tests.csproj --no-restore --filter "FullyQualifiedName~SqlServerMigrationAllowsIdenticalUnverifiedProfiles"
unset DISCOVERJESUS_TEST_SQLSERVER_MODE
```

For completion and retry validation, select
`FullyQualifiedName~SqlServerSelfRegistrationCreatesGrantlessAccountsAndSupportsRetry`
instead. This uses software-generated WebAuthn attestations through the
in-process registration endpoints, enables self-registration only in that test
host, and checks invalid-origin rejection, account/profile/passkey persistence,
same-response retry without duplicate records, rejection of matching profiles,
and absence of authoring grants or sessions. It does not test native iOS,
hosted API configuration, concurrent completions, or transaction rollback.
The owner reported that the earlier version of this SQL-backed completion test
passed on 2026-12-10 and the revised version passed on 2026-12-22.

The separate `SqlServerConcurrentCompletionAndFailedSaveRemainAtomic` test
coordinates two matching completion requests while the first holds its lock,
and injects a SQL error into an account-audit insert to check rollback and
retry. The prior version of this test passed against the disposable catalog on
2026-12-11; the owner reported that the revised test passed on 2026-12-22.
It uses test-only interceptors and does not change application configuration.
One coordinated race and one injected failure do not exhaustively validate
concurrency or failure handling.

The separate `SqlServerSelfRegisteredPasskeyCanSignInToStudioOnlyAfterAuthoringGrant`
test uses simulated passkeys and real session authentication to check
registration, grant-dependent sign-in, grant auditing, and session access after
revocation. It also checks adding a second passkey, rejecting removal of the
last passkey, revoking the original credential, and signing in with the second
credential under the same account and grant. It uses two configured test
origins and does not validate physical devices or the hosted environment. The
owner reported that this SQL-backed test passed against the disposable catalog
on 2026-12-22.

`SqlServerSelfRegisteredAuthorCanRecoverWithOperatorInvitation` checks the
recovery mechanism for an enabled, granted self-registered account, including
revocation, replacement enrollment, invitation replay, and retained account
and grant. It cannot verify the operator's real-world identity checks or record
handling. The owner reported that this SQL-backed test passed against the
disposable catalog on 2026-12-22.

`SqlServerMigrationBootstrapsAndRevokesSessionsWhenGrantsChange` checks the
actual EF migration, bootstrap service, grant procedure call, audit records,
and session revocation using synthetic accounts. It has not yet been run on
SQL Server and does not check the hosted API login or bootstrap concurrency.
The platform owner made running this isolated test optional for EPIC-004 in the
startup development environment; hosted access and deployment still need
verification.

The test verifies the catalog name and metadata visibility, obtains a
catalog-scoped application lock against concurrent runs of this workflow, and
refuses to proceed if user-defined objects, types, or database triggers are
present. The lock does not prevent unrelated clients from changing the
catalog; exclusive use is still required. It applies the full migration chain
and creates synthetic accounts and profiles. It never drops the catalog or
removes the created objects or data, including after failure. The resulting
catalog is not empty, so a repeat requires a separately prepared empty
disposable catalog. Other SQL integration tests reject this mode; do not run
the full suite with it enabled. The owner reported a successful run of the
migration/profile test in this mode on 2026-12-09, the completion/retry test
on 2026-12-10 and 2026-12-22, and the concurrency/rollback test on 2026-12-11
and 2026-12-22.

## OpenAPI contract verification

The backend's [OpenAPI document](api/openapi.json) describes this API. It is
separate from the shared repository's OpenAPI document and dynamic-content
schemas; those documents must not be substituted for it.

`OpenApiContractTests` requests `/swagger/v1/swagger.json` from an in-process
Development test host and compares the entire JSON document with the
checked-in contract. It also checks that Swagger is unavailable in Staging
and Production.
Whitespace and object-property order do not affect the comparison; array order
and document values do. The existing CI test command runs this check and fails
on drift. This checks generated API metadata, not conformance of every endpoint
response or JSON content payload.

Run the check without a database or running backend:

```sh
dotnet test Tests/DiscoverJesus.Api.Tests.csproj --configuration Release --filter FullyQualifiedName~OpenApiContractTests
```

The test host supplies a non-secret configuration value for startup and does
not open a database connection. It writes the served document to
`Tests/bin/Release/net10.0/TestResults/openapi.generated.json`, including when the
comparison fails. CI uploads this as the `generated-openapi` artifact.

For an intentional API change, inspect that generated document and review the
contract difference before updating:

```sh
cp Tests/bin/Release/net10.0/TestResults/openapi.generated.json api/openapi.json
git diff -- api/openapi.json
dotnet test Tests/DiscoverJesus.Api.Tests.csproj --configuration Release --filter FullyQualifiedName~OpenApiContractTests
```

Commit intentional API and contract changes together. Do not refresh the
contract merely to bypass an unexplained mismatch.
