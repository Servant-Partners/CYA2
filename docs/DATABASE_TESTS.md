# MySQL integration tests

`tests/Cya2.Database.Tests` exercises the real migrator and Infrastructure repositories against disposable MySQL 8.4.11 Linux containers, matching the reported Azure server's MySQL version. It never loads application configuration, user secrets, or an external database connection string.

## Run locally

Install Docker Desktop (Linux containers), start its engine, and install the .NET SDK selected by `global.json`. Docker CLI must be on PATH. The first run downloads `mysql:8.4.11` from Docker Hub.

From the repository root in PowerShell:

```powershell
$env:CYA2_RUN_MYSQL_TESTS = '1'
dotnet test tests/Cya2.Database.Tests/Cya2.Database.Tests.csproj --configuration Release
Remove-Item Env:CYA2_RUN_MYSQL_TESTS
```

Set the variable before test discovery. In Visual Studio, restart the IDE from an environment with that variable set and rediscover tests, or use the terminal command above. Ordinary solution runs without the variable report these tests as **skipped**. When enabled, missing Docker, image-pull failures, startup failures and database errors fail tests; they are not silently skipped. Docker command failures include the exit code and diagnostic output with the generated MySQL password redacted, so CI failures can distinguish image-pull and daemon errors.

The fixture generates credentials, starts a loopback-only random host port, waits for MySQL readiness, creates a fresh database and restricted runtime identity for each test, and removes the container after execution. It does not mount host data or reuse a developer database. A forcibly terminated test host can leave a container behind: remove only the container with the generated `cya2-tests-` name shown by `docker ps -a` using `docker rm --force <container-name>`.

The fixture explicitly creates each database with default character set `utf8mb4` and collation `utf8mb4_0900_ai_ci`. It does not test a database with an incompatible `utf8mb3` default or prove deployed Azure MySQL 8.4 behavior. Verify database-level defaults and run a synthetic UI import in each target environment; see [Azure setup](AZURE_SETUP.md#4-create-the-fresh-database-and-initialize-the-schema).

## Coverage

- Fresh initial-schema setup through the built DatabaseMigrator executable; required columns, snapshot precision and absence of migration history; rejection of reruns on a nonempty database without changing the tested data.
- Runtime identity limited to SELECT, INSERT, UPDATE, DELETE and CREATE TEMPORARY TABLES; persistent CREATE/ALTER/DROP and GRANT denied.
- Canonical donation writes, donor deduplication, stale-contact removal, retained DateCreated, and donation repository readback.
- Contact freshness: unchanged timestamps, exact/casing-only retained-value changes, new values with null DateModified, removed values, rollback-restored timestamps and untouched donors outside the upload.
- Injected contact-insert failure after donor/donation writes verifies the transaction leaves no partial persistent data.
- Donation backup/replacement/rollback restores donations and contacts and removes new orphan donors.
- Atomic accounting staging/publication, full backup/replacement/rollback including rows before the replacement window.
- Publication failures preserve existing rows, contacts and snapshots; rollback restores touched donors whose only prior gifts predate the replacement window; pre-cancelled replacement preserves data.
- Missing donation snapshot produces a safe failed rollback without deleting data.
- Constituent identity: shared donors across funds, organization IDs excluded from credited identities, ambiguous names kept separate, verified direct contacts preserved on soft-credit-only uploads, and full rollback of historical relinking.
- Soft-credit recipient IDs: shared direct/soft IDs across funds, distinct IDs, blank-ID rejection, preservation of intermediary and recipient IDs, retained donation re-resolution and rollback.
- Stable source IDs preserve direct contact timestamps; distinct retained soft credits do not inherit another donor's contacts.
- User administration: self-lockout and concurrent administrator deletion, duplicate-email races, failed deletion, combined profile/access rollback, default-account reconciliation, non-login intern account lifecycle, and language/Google-binding updates that do not overwrite newer administrator changes. Browser and deployed-database acceptance remain separate.
- Required audit failures roll back bootstrap, user creation/update/deletion, both import publications and both rollback phases. Tests verify shared start/completion OperationId, numeric actor/target preservation after deletion, idempotent reconciliation excluding completed/current-host/recent work, and the 90-day cutoff boundary. See [audit operations](AUDIT_OPERATIONS.md).

`ImportValidationTests` also runs without Docker and exercises the actual processors with synthetic in-memory Excel workbooks and fake persistence. Coverage includes required Constituent ID and Soft Credit Recipient ID headers, allowed blank values where applicable, leading-zero ID preservation, source-ID preservation during duplicate consolidation, soft-credit contact exclusion in serialized evidence, exact published amounts and dates, invalid/empty rejection, domain invalidation, pre-cancellation, uncertain outcomes and shared write serialization. MySQL cases remain opt-in. Accounting no longer uses local-infile loading or partial live-write fallbacks. See [the import safety contract](IMPORT_SAFETY.md); the constituent schema is defined in the evolving initial schema, not a new migration.

These tests do not exercise OAuth or Blazor UI uploads, or prove hosting configuration, production workload performance, initialization recovery after partial DDL, lost commit acknowledgements, or account/subaccount reporting semantics.

## CI

The build/development-deploy workflow runs on pull requests to main, pushes to main, and manual dispatch. It invokes `.github/workflows/mysql-integration-tests.yml` as a reusable job; that workflow can also be dispatched independently. The job pulls the same MySQL image as the fixture before tests start, retrying up to three times with bounded timeouts to tolerate transient registry failures. Persistent pull failures still fail the job; update the workflow image when changing the fixture version. The job explicitly enables disposable Docker tests, rejects missing reports, skipped tests and missing representative MySQL cases, uploads its TRX report and removes interrupted containers. No secrets or external MySQL service are needed. The ordinary build job separately runs Application, Web and Database projects with per-project TRX files; its database run skips the opt-in MySQL cases.

Pull requests never deploy. The existing GitHub development deployment waits for both the build/test job and the disposable-MySQL job. This does not gate the separately Visual Studio-published production/test application or prove deployed-provider behavior; validate successful GitHub runs and the actual deployment target before relying on these checks. Branch protection and required status checks must be configured separately in GitHub. Browser acceptance, separate-process concurrency, actual process-kill recovery and production-scale workload validation remain separate.
