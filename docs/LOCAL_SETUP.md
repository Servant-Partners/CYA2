# CYA2 Local Setup (Draft)

Current production findings and acceptance work are tracked in [Production review](PRODUCTION_REVIEW.md). This guide documents procedures, not proof that a deployment has passed them.

For a fresh production installation on Azure App Service and Azure Database for MySQL, use [Azure production setup](AZURE_SETUP.md). This document focuses on local development and testing.

> **Status: Draft**
>
> This document records the local setup information currently available in the repository. Values for environment variable, user secrets, etc are marked **Required from project owner**.
## 1. Application overview

CYA2 is a .NET Blazor application using:

- .NET 10 for the web, Core, Application, Infrastructure, Shared, and test projects.
- Dapper for database access.
- MySQL through `MySql.Data`.
- Radzen Blazor components.
- Google OAuth for sign-in.
- EPPlus for Excel import and export.

The application database is a new database. It is populated from current exports from the authoritative donor system and QuickBooks, not by migrating a previous application database.

## Local Visual Studio and MySQL test walkthrough

Use this walkthrough to run CYA2 from Visual Studio, connect it to an empty local MySQL database, sign in as the first administrator, and upload synthetic test workbooks. You open the existing CYA2 solution; do not create a new Visual Studio project.

### 1. Install and start the local prerequisites

Install the .NET SDK version in `global.json`, Visual Studio with the ASP.NET and web development workload, MySQL Server 8.0 or later, and MySQL Workbench. Workbench manages the database, but the MySQL Server service is the component that must be running for CYA2 to connect.

Start the MySQL Server service and confirm that Workbench can connect to `localhost` with an account that can create databases and tables.

### 2. Open and configure the existing solution in Visual Studio

1. Clone the repository to a directory of your choice. In these instructions, `<repository-root>` means the directory that contains `Cya2.sln`, `src`, `tools`, and `database`.
2. Open `<repository-root>\Cya2.sln` in Visual Studio.
3. Restore NuGet packages if Visual Studio does not restore them automatically.
4. In Solution Explorer, right-click `src/Cya2.Web/cya2.csproj` (`cya2`) and select **Set as Startup Project**.
5. Select the `https` launch profile. Its local address is `https://localhost:7243`.
6. If prompted, trust the ASP.NET Core development HTTPS certificate. Google OAuth requires HTTPS.

Do not run the application yet; create and initialize its empty database first.

### 3. Create an empty local database in MySQL Workbench

Open a SQL tab in Workbench using a local account that can create databases and execute:

```sql
CREATE DATABASE cya2_test
  CHARACTER SET utf8mb4
  COLLATE utf8mb4_0900_ai_ci;
```

Use a different database name if `cya2_test` already exists. Do not use an existing database that contains application tables or real data.

Verify the database-level defaults before initializing:

```sql
SELECT SCHEMA_NAME, DEFAULT_CHARACTER_SET_NAME, DEFAULT_COLLATION_NAME
FROM information_schema.SCHEMATA
WHERE SCHEMA_NAME = 'cya2_test';
```

Expect `utf8mb4` and `utf8mb4_0900_ai_ci`. A database created by a hosting provider may instead inherit a different default, even when its application tables use `utf8mb4`. Import staging relies on the database default and can fail with MySQL error 1253 if it is incompatible. For diagnosis and controlled correction of an existing database, see [Azure setup](AZURE_SETUP.md#4-create-the-fresh-database-and-initialize-the-schema); changing the database default does not convert existing tables or data.

For this local test setup, the same local MySQL account can initialize the schema and run the application. A production deployment must use separate restricted runtime and schema setup accounts.

### 4. Initialize the schema from PowerShell

Open PowerShell in the repository root. Replace `<repository-root>` with the path where you cloned CYA2:

```powershell
Set-Location "<repository-root>"
```

Set a connection string for the empty database. Replace only the placeholder values in your PowerShell session; do not add credentials to a tracked file:

```powershell
$env:CYA2_SCHEMA_CONNECTION_STRING = "Server=localhost;Port=3306;Database=cya2_test;User ID=<your-mysql-user>;Password=<your-mysql-password>;SslMode=Disabled;"
```

Run the database migrator:

```powershell
dotnet run --project tools/Cya2.DatabaseMigrator -- --initialize
```

The initializer reads `CYA2_SCHEMA_CONNECTION_STRING` and applies `database/schema/001_InitialSchema.sql` to an empty database. It records no migration history and does not apply incremental migrations during pre-production. The application does not create or alter persistent tables.

Refresh `cya2_test` in Workbench after the command succeeds. Tables such as `Users`, `Accounts`, `DonationData`, and `AccountingData` should appear.

### 5. Add local secrets for the application

From the same PowerShell window, set the Web project's local-only secrets. Use your local MySQL credentials and the Google OAuth values from your Google Cloud project:

```powershell
dotnet user-secrets set "ConnectionStrings:default" "Server=localhost;Port=3306;Database=cya2_test;User ID=<your-mysql-user>;Password=<your-mysql-password>;SslMode=Disabled;" --project src/Cya2.Web/cya2.csproj
dotnet user-secrets set "Authentication:Google:ClientId" "<google-client-id>" --project src/Cya2.Web/cya2.csproj
dotnet user-secrets set "Authentication:Google:ClientSecret" "<google-client-secret>" --project src/Cya2.Web/cya2.csproj
dotnet user-secrets set "InitialAdminBootstrap:Email" "<your-google-email>" --project src/Cya2.Web/cya2.csproj
dotnet user-secrets set "InitialAdminBootstrap:Name" "<your-display-name>" --project src/Cya2.Web/cya2.csproj
```

In Google Cloud, add this authorized redirect URI to the OAuth client:

```text
https://localhost:7243/signin-google
```

The Google account used to sign in must use the exact email configured in `InitialAdminBootstrap:Email`.

`MySql.Data` uses `SslMode=Disabled` for a local server that does not use TLS; it does not accept `SslMode=None`. If you previously configured `SslMode=None`, rerun the `dotnet user-secrets set "ConnectionStrings:default" ...` command above before starting the web application. Production connections must use the TLS mode and certificate configuration required by the production database host.

### 6. Run, sign in, and upload test data

1. In Visual Studio, start the `cya2` project with the `https` profile, or press **F5**.
2. Browse to `https://localhost:7243` if Visual Studio does not open it automatically.
3. Sign in with the configured Google account.
4. On this empty database, the first successful sign-in creates the configured user as an application `Admin`.
5. Use the application import workflows to upload only synthetic `.xlsx` donation and accounting test files.
6. Use MySQL Workbench to inspect the imported rows and confirm the expected results.

After the first administrator is created, remove the bootstrap secrets:

```powershell
dotnet user-secrets remove "InitialAdminBootstrap:Email" --project src/Cya2.Web/cya2.csproj
dotnet user-secrets remove "InitialAdminBootstrap:Name" --project src/Cya2.Web/cya2.csproj
```

Create any later users through the application's Admin user-management flow. To completely reset this test environment, drop `cya2_test`, recreate it, rerun the initialization command, and repeat the bootstrap process.

## 2. Prerequisites

### .NET SDK

All projects currently target `net10.0`.

Install the .NET SDK version specified by the repository's root `global.json` file:

```text
10.0.401
```

The `global.json` configuration allows later patch updates in the same feature band and does not allow prerelease SDKs. The GitHub Actions workflow uses the same `10.0.401` SDK version.

On Windows, install the pinned SDK with Windows Package Manager and approve the administrator prompt:

```powershell
winget install --id Microsoft.DotNet.SDK.10 --exact --version 10.0.401 --source winget
```

From the repository root, verify installation and SDK selection:

```powershell
dotnet --list-sdks
dotnet --version
```

The SDK list should include `10.0.401`. With that version installed and no later patch in the same feature band, `dotnet --version` should return `10.0.401`. Other SDKs, including .NET 11, can remain installed side by side; `global.json` keeps this repository on the .NET 10 SDK feature band. The application still targets `net10.0`.

If Visual Studio or an existing terminal does not detect the installation, restart it and verify again. Installing an SDK locally does not change GitHub-hosted runners; all three workflows already select the matching SDK, either explicitly or through `global.json`.

### MySQL

The initial schema targets MySQL 8.0 or later because it uses the `utf8mb4_0900_ai_ci` collation.

**Required from project owner or database administrator:**

- Supported MySQL version and exact minimum version.
- Local MySQL installation or container instructions.
- Local database host and port.
- Local database name.
- Name and credentials for the schema setup account.
- Name and credentials for the restricted application account.
- Confirmation that the application account has the required data permissions and `CREATE TEMPORARY TABLES` permission for import staging.

### Google OAuth

The application uses the Google OAuth callback path:

```text
/signin-google
```

With the current local launch settings, the HTTPS callback URI is:

```text
https://localhost:7243/signin-google
```

The HTTP URL is not an appropriate OAuth redirect URI for normal local sign-in.

**Required from project owner:**

- Google Cloud project to use for local development.
- OAuth client ID.
- OAuth client secret.
- Authorized redirect URI configuration.
- Authorized JavaScript origins, if required by the Google configuration.
- Google account(s) allowed to sign in during development.

## 3. Get the source and restore dependencies

Clone the repository into any local parent directory, then run the remaining commands from `<repository-root>`:

```text
git clone <repository-url>
cd Cya2
dotnet restore Cya2.sln
```

For example, if the repository was cloned to `D:\source\Cya2`, then `<repository-root>` is `D:\source\Cya2`. All paths in this document that begin with `src`, `tools`, `database`, or `tests` are relative to that directory.

The repository's solution is `Cya2.sln`, used by Visual Studio and CI. Its `src` solution folder contains these production projects:

- `src/Cya2.Web/cya2.csproj` — the Blazor web application.
- `src/Cya2.Core/Cya2.Core.csproj`.
- `src/Cya2.Application/Cya2.Application.csproj`.
- `src/Cya2.Infrastructure/Cya2.Infrastructure.csproj`.
- `src/Cya2.Shared/Cya2.Shared.csproj`.

The `tests` solution folder contains all three test projects:

- `tests\Cya2.Application.Tests\Cya2.Application.Tests.csproj`.
- `tests\Cya2.Web.Tests\Cya2.Web.Tests.csproj`.
- `tests\Cya2.Database.Tests\Cya2.Database.Tests.csproj`.

The `tools` solution folder contains `Cya2.DatabaseMigrator`. The solution contains nine projects: five production projects, three test projects and the migrator. No benchmark projects are retained; add a focused benchmark only when a specific measurement is needed.

No separate test-only solution is required. Tests can run from Visual Studio Test Explorer with `Cya2.sln` open, from an individual test project, or with `dotnet test Cya2.sln`. See [MySQL integration tests](DATABASE_TESTS.md) for the database suite's opt-in requirements.

Build the solution with:

```text
dotnet build Cya2.sln
```

Run the application and Web unit tests separately with:

```text
dotnet test tests\Cya2.Application.Tests\Cya2.Application.Tests.csproj
dotnet test tests\Cya2.Web.Tests\Cya2.Web.Tests.csproj
```

### Application source organization

`src\Cya2.Application` groups each feature's contracts, DTOs and services together rather than using project-wide `Interfaces`, `DTOs`, `Models` and `Services` folders:

| Folder | Responsibility |
| --- | --- |
| `Accounts` | Account access listings, selection/context, fact access, calculations, intern accounts and fund references. |
| `Administration` | Administrative account/user operations and overview preload. |
| `Auditing` | Audit event contracts and application service. |
| `Caching` | Cache contracts, keys/models, implementations, loaders, invalidation and warmup coordination. |
| `Donations` | Donation query/presentation services and DTOs. |
| `Donors` | Donor queries, current-contact hydration, export and DTOs. |
| `Expenses` | Expense query/presentation services and DTOs. |
| `Identity` | Google sign-in, authorization, user identity/settings and session state. |
| `Imports` | Upload admission, previews, import/rollback contracts, orchestration, diagnostics and progress. |
| `Reporting` | Dashboard projections, accounting processing, reverse balances and date-range selection. |
| `Extensions` | Central Application dependency-injection registrations. |

The existing `Cya2.Application.Interfaces`, `.DTOs`, `.Models`, `.Services` and `.Diagnostics` namespaces are intentionally preserved so callers do not need unrelated changes. This is a source-layout change only: dependency direction, registrations/lifetimes, cache semantics, import safety and database-unavailable startup behavior are unchanged. New files belong in their owning feature, not in new project-wide type folders.

Large services delegate cohesive calculations to internal collaborators: `DonorSummaryBuilder` handles donor aggregation, while `DashboardSummaryBuilder` and `DashboardVisualizationBuilder` handle financial summaries and monthly series. Their public service contracts and constructors remain unchanged; cache/fact loading stays behind the existing application services.

The unused legacy donation/donor entity graph, its contact/address value objects, unused DTOs/enums and empty repository/queue placeholders have been removed. Active donation and donor flows use the existing read models, canonical import write models and current-state contact projections. Only obsolete tests of the removed entity graph were retired; current import, anonymity, identity, frequency and missing-gift tests remain.

### Web component organization

Routed pages retain account/date selection, authorization and data-loading coordination. Feature components under `src\Cya2.Web\Components` own the extracted workflows and presentation:

| Folder | Responsibility |
| --- | --- |
| `Administration` | `AdminImportActions` owns donation/accounting upload confirmation, progress admission and rollback. Notifications return to Admin's existing notice policy; a Blazor section renders the rollback overlay outside the collapsible toolbar. |
| `Reporting` | Home's fixed-period summary cards, missing-gift disclosure and account visualization chart. |
| `Donations` | Giving grid, donation list, chart controls/series and shared anonymous/non-anonymous donor labels. |

Pages keep disclosure/chart selection state that must survive switching views. Donor contact dialogs still use the already-loaded contact projection rather than fetching contacts on a click. Existing page-local unscoped styles intentionally continue to cover these child components; this extraction does not introduce a new CSS strategy.

`App.razor` remains the active router; the unused alternate router and confirmation-dialog prototype were removed. The host still registers the Infrastructure database guard, startup probe and availability monitor; the duplicate Web guard was removed without changing limited-mode behavior. The root `.github\copilot-instructions.md` is the repository-wide instruction source; the stale nested Web copy was removed.

## 4. Create and initialize the local database

The schema script is stored at:

```text
database/schema/001_InitialSchema.sql
```

This script creates the clean application schema, including the operational tables and rollback tables. It does not load donor data, accounting data, fake data, users, or secrets.

Create an empty local database first with database defaults `utf8mb4` / `utf8mb4_0900_ai_ci`; verify them using the query in the walkthrough above. Then initialize it with the standalone runner using the setup account:

```powershell
$env:CYA2_SCHEMA_CONNECTION_STRING = "Server=<local-host>;Port=<port>;Database=<database-name>;User ID=<setup-user>;Password=<setup-password>;SslMode=<local-development-mode>;"
dotnet run --project tools/Cya2.DatabaseMigrator -- --initialize
```

The command above is an example only. Do not replace the placeholders with real credentials in this document.

The `--initialize` option applies `database/schema/001_InitialSchema.sql` only to an empty database; it creates no migration history and does not support incremental migrations during pre-production. MySQL DDL may leave a partially initialized database if setup fails. Investigate before retrying and never recreate a populated database without an approved preservation plan. The application does not create, alter, or drop persistent tables during normal operation. Donation imports create session-scoped temporary staging tables; the runtime account therefore needs the separate MySQL `CREATE TEMPORARY TABLES` permission for that workflow.

Pre-production schema changes belong in the initial schema. Existing databases require a separately reviewed, non-destructive reconciliation plan; running the initializer again or without `--initialize` is not a migration strategy.

The setup account and restricted application account are MySQL database-infrastructure users. Create them with the DBA, hosting provider, or a protected provisioning process. The Blazor application and migration runner consume their connection strings but do not create database users or manage their passwords.

Use two database accounts:

- A schema setup account with the permissions required to create or update the schema.
- A restricted application account for normal operation. It should not have `CREATE`, `ALTER`, `DROP`, or other persistent schema-management permissions. It does need the data permissions required by the application and `CREATE TEMPORARY TABLES` for imports.

## 5. Configure the application

### Connection string

The application reads the `ConnectionStrings:default` setting. `Program.cs` also accepts the `MYSQLCONNSTR_default` environment variable, which overrides the configured connection string when present.

Use local secrets or environment variables rather than committing a real connection string. A safe placeholder shape is:

```text
Server=<local-host>;Port=<port>;Database=<database-name>;User ID=<application-user>;Password=<local-password>;SslMode=<local-development-mode>;
```

The setup account used to apply the schema should not be the runtime account used by the application.

### Google authentication settings

Configure these values outside committed JSON files, preferably with .NET user secrets for local development:

```text
Authentication:Google:ClientId=<google-client-id>
Authentication:Google:ClientSecret=<google-client-secret>
```

For the local HTTPS profile, register:

```text
https://localhost:7243/signin-google
```

The repository's Development configuration has `Development:BypassGoogleAuth` set to `false`. Do not enable a bypass as a substitute for configuring authentication unless the project owner explicitly defines a safe development-only procedure.

### Import settings

The code recognizes the following optional settings:

```json
{
	  "Import": {
	"MaximumUploadBytes": 5120000
  }
}
```

Financial replacements now use validated temporary staging and one atomic publication transaction. Legacy `BatchSize`, `UseLocalInfile` and `MaxAttempts` settings do not control these imports; local-infile loading and live-write retry/fallback have been removed. Ensure the initial schema is compatible with the application version; existing databases require a reviewed reconciliation plan. See [import safety](IMPORT_SAFETY.md).

Uploaded donation and accounting workbooks must use the `.xlsx` extension and are limited to 5,000 KB (5,120,000 bytes). The application validates the OOXML package signature before retaining a preview. This limit was selected because current workbooks are below 3,000 KB while allowing room for growth.

### Cache settings

The current configuration supports:

```json
{
  "CacheInvalidation": {
	"EnableDataVersionMonitor": true,
	"MonitorIntervalMinutes": 15
  }
}
```

These settings are optional unless a local test requires different cache behavior.

### Import retention

The production retention policy for in-memory upload previews and import progress records is a maximum of 15 minutes. Cleanup runs every minute, and terminal progress records may also be removed when the progress dialog closes. The same 15-minute policy applies to local and other deployed environments unless a future documented policy change is approved.

## 6. Bootstrap the initial administrator

On a database with no `Users` records, the first administrator is provisioned automatically during Google sign-in only when the verified Google email exactly matches the configured bootstrap email. The provisioned user receives the `Admin` authorization level, the configured display name, English language, and no default account.

Set these values outside committed JSON files. For local development, use the Web project's .NET user secrets:

```powershell
dotnet user-secrets set "InitialAdminBootstrap:Email" "admin@example.test" --project src/Cya2.Web/cya2.csproj
dotnet user-secrets set "InitialAdminBootstrap:Name" "Initial Administrator" --project src/Cya2.Web/cya2.csproj
```

For a deployed environment, configure the equivalent secret-store or environment values:

```text
InitialAdminBootstrap__Email=<initial-admin-email>
InitialAdminBootstrap__Name=<initial-admin-display-name>
```

The bootstrap path is unavailable when either value is empty, when the signed-in Google email does not match, or after any `Users` record exists. After the first administrator signs in, remove these settings from local secrets or the deployment secret store. All later users must be created through the Admin user-management flow, which preserves the normal email-first Google account linking process.

Do not place a real email address, Google subject identifier, display name, or password in this document or in source control.

## 7. Run the application

The repository provides these local launch URLs:

```text
HTTPS: https://localhost:7243
HTTP:  http://localhost:5211
```

Use HTTPS for Google OAuth:

```text
dotnet run --project src/Cya2.Web/cya2.csproj --launch-profile https
```

The available project launch profiles are `https`, `Development`, and `cya2`. The `https` profile is recommended for local development because it uses the registered OAuth callback URL.

If the local HTTPS certificate is not trusted, trust the development certificate using the standard .NET development-certificate procedure for the operating system.

On startup, the application performs a database availability check. If the database is unavailable, it is expected to enter limited mode rather than crash.

### Azure deployment

The repository workflow is `.github/workflows/azure-webapps-dotnet-core.yml`. It currently:

- Validates pull requests to `main`, pushes to `main`, and manual dispatches; pull requests do not deploy.
- Installs the .NET SDK `10.0.401` specified by the repository workflow and `global.json`.
- Restores and builds `Cya2.sln`, tests each project with separate TRX reports, and runs disposable MySQL tests as a separate reusable job. Fork PRs skip the secret-dependent Gitleaks action and report that limitation.
- On pushes to `main` and manual dispatches, publishes `src/Cya2.Web/cya2.csproj` and deploys to the configured development Web App only after both jobs pass.

This workflow targets the separate development app, not the current Visual Studio-published production/test app. Its checks and GitHub branch-protection settings are not substitutes for verifying that release process.

The deployment requires the Azure OIDC secrets configured in GitHub Actions: `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID`. The Azure Web App still requires its production connection string, Google OAuth settings, and other environment-specific values to be configured outside the repository.

## 8. Load development data

Opt-in synthetic donor and accounting **SQL** fixtures are available in [database/fixtures](../database/fixtures/SYNTHETIC_DATA_README.md). Load them only into an isolated development/test database after schema initialization. They are not Excel import workbooks and do not prove the upload/parsing pipeline. Approved donor/QuickBooks workbook fixtures and end-to-end coverage remain A13/B07 in the production review.

For local testing, use only:

- Clearly synthetic donor records.
- Clearly synthetic accounting records.
- Synthetic Excel files that contain no real donor or financial information.

The normal initial population workflow is:

1. Apply the database schema.
2. Export current donor data from the third-party donor system.
3. Export current accounting data from QuickBooks.
4. Upload the exports through the application workflows.
5. Review validation results and reconcile counts and totals.

Real exports must remain outside source control.

## 9. Secrets and local-only values

The following values must be supplied locally and must not be committed:

- Database passwords and connection strings.
- Google OAuth client secrets.
- Production or third-party database credentials.
- Real donor-system exports.
- Real QuickBooks exports.
- Real user emails or Google subject identifiers, unless the repository's secret-handling policy explicitly permits them.

Recommended local storage options are .NET user secrets, environment variables, or a local secret manager. Do not put these values in `appsettings.json`, `appsettings.Development.json`, documentation, SQL scripts, or test fixtures.

## 10. Remaining owner and environment decisions

The guide above already documents MySQL 8.0+, database creation, setup/runtime account responsibilities, temporary-table grants, example TLS/connection settings, tooling, and disabled-by-default local infile. These procedures still need environment verification; they are not missing instructions.

- Supply approved Google project/client/test-user secrets outside source control and verify exact redirects.
- Execute the Docker tests against the selected MySQL version and prove restricted-user staging/rollback behavior.
- Approve synthetic Excel fixtures; existing SQL fixtures are distinct from workbook tests.
- Confirm actual Azure resource names, private network, runtime/TLS settings and production configuration through the private pre-live deployment checklist (review stage B).
- Approve operational retention, access, recovery and release policies with the organization.

EPPlus licensing decision: Servant Partners is a legal US nonprofit using CYA2 only for internal operations. The application is not sold, licensed, or provided to other organizations. Retain the existing Polyform Noncommercial notices and review licensing before any change to this use.
