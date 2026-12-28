# CYA2 Cache Architecture

## Cache diagnostics

The Web host logs aggregate, process-local cache diagnostics every 30 minutes and after a successful central rebuild, cache invalidation, committed donation/accounting import, or rollback with committed or uncertain changes. Invalidation and rebuilding can overlap, so a snapshot is not an atomic view of all caches and does not imply a rebuild has finished. Failed or rejected imports do not produce an import-completed event. The rollback-completed event includes partial and uncertain outcomes and is not evidence that a rollback succeeded; use the restricted audit stream to determine the outcome.

Set `CacheDiagnostics:Enabled` to `false` to disable periodic snapshots only. `CacheDiagnostics:IntervalMinutes` defaults to 30 and must be an integer from 1 through 1440; invalid settings disable periodic snapshots and log a warning without affecting startup or event-triggered snapshots. `Cya2.Application.Services.CacheDiagnostics` requires Information-level logging; the default configuration enables that category. Azure App Service logging must also retain Information events for these messages to reach its configured sink.

Each snapshot reports entries for shared donation/accounting facts, user-overflow donation/accounting facts, Home summaries, balances, Admin shared data, donor summaries, missing-gift summaries and donor contacts. Row counts are included where meaningful; they sum stored rows across entries and can count the same record more than once. Other caches and transient rebuild/import data are not included. The two shared fact caches additionally expose their existing eviction-budget estimates, not measured object sizes. A separate message reports process working set and `GC.GetTotalMemory(false)` managed memory in bytes; neither is cache-specific, and managed memory is not a forced collection or a retained-heap measurement. The process working set also includes native memory. Memory and cache counts must not be added together. Per-cache samples are individually synchronized, not globally simultaneous.

Logs include aggregate counts, cache names, event kinds and numeric generations only, never cache keys, donors, contacts, intern identities, fund/subfund names or transaction values. The diagnostics neither query the database nor load, warm, evict or retain financial facts. Logging is observational and is not an audit or an alert; configure restricted access, retention and monitoring separately. See [restricted audit operations](AUDIT_OPERATIONS.md) for authoritative audit outcomes and their 90-day retention.

> Canonical cache architecture and implementation reference, including the former Web/Admin supplement consolidated on 2026-12-01. Donation publication invalidates Donations and DonorContacts after commit, and conservatively on uncertain commit outcomes; rejected/confirmed pre-commit failed uploads do not invalidate. See [import safety](IMPORT_SAFETY.md) for staging, atomic publication and validation limits. The [production review](PRODUCTION_REVIEW.md) tracks remaining implementation and acceptance work; this reference is not deployment approval.

## Purpose

Donation reads resolve AccountId through current configuration (`NormalDonationAccountMappings` and `DonationAccountAssociations`). Account/subaccount metadata changes now clear and fence shared and user-overflow donation fact caches, donor presentation caches and missing-gift caches, including entries whose donation generation has not changed. Existing metadata generation handling continues to rebuild summaries/overview. This prevents removed or conflicting mappings from remaining visible through cached data; authorization is still revalidated before financial access.

Rollback invalidates all domains after success, partial committed changes or uncertain commit outcomes, including when a combined donation/accounting rollback fails in only one domain. Cache notification failures are reported separately from database outcomes; a committed write is not relabeled as an uncommitted failure. These notifications are not a durable retry mechanism: reload and verify after a refresh warning. See the import safety contract for reconciliation requirements.

The application uses several coordinated cache layers to reduce duplicate database work in Blazor Server circuits while preserving correct account, date-range, and authorization behavior.

The design has two goals:

1. Reuse data when the same account and request are loaded repeatedly.
2. Ensure all derived data is discarded when underlying account or financial data changes.

A cache hit is only correct when the cached value still represents the current user authorization, account metadata, data range, and database state.

## Cache layers

### Admin overview warmup and fallback

`IAdminCacheWarmupCoordinator` queues the central rebuild after invalidation. Full invalidation delegates scheduling to domain invalidation, avoiding a duplicate request. Admin Overview waits for an active rebuild before attempting a fallback, so a temporary shared-cache miss does not immediately trigger account-by-account database work. Concurrent requests for the running generation and its summary coverage are coalesced without a redundant follow-up. New generations or summary upgrades request one follow-up, including when the active rebuild fails. Requests after a completed or failed rebuild remain retryable. If the rebuild is unavailable or fails, `AdminPreloadService` loads the overview donation and accounting facts in bulk, calculates the DTOs in memory through `RebuildOverviewFromDataAsync`, and writes the result to the shared overview cache. The Blazor overview remains in its loading state until those financial DTOs are available; it does not render zero-valued placeholder rows.

The application-start rebuild uses one temporary bulk source-data context to calculate Admin Overview, Home summary entries, numeric balances, and missing-gift warnings. It does not seed the authoritative donation/accounting fact caches or user-scoped overflow caches with those bulk rows. Only the derived results and required metadata/contact projections are retained; source rows become eligible for collection when the rebuild finishes. Consequently, opening Account Summaries after startup reuses the four-period entries already created without retaining transaction facts for every account. Donation, accounting, or account-metadata invalidation regenerates these derived entries in bulk, not the demand-driven fact caches.

### 1. Authoritative donation/donor and accounting caches

**Primary types:**

- `IDonationDataCache` / `DonationDataCache`
- `IAccountingDataCache` / `AccountingDataCache`
- `IDonationDataCacheLoader` / `DonationDataCacheLoader`
- `IAccountingDataCacheLoader` / `AccountingDataCacheLoader`
- `DonationDataCacheKey` / `AccountingDataCacheKey`

**Registration:** singleton.

The two authoritative caches are shared, compact account-level fact stores used by Home, Donations, Expenses, Donors, and account calculations. They intentionally avoid complete page DTOs, page state, totals, authorization state, and duplicated current contact projections.

The donation/donor cache contains one entry per account and standard date range, regardless of the selected fund:

- Donations
- Subaccounts

The cached donation records retain their original `Fund`. Primary and merged-subfund rows are available for combined account totals; separate-subfund rows remain identifiable for separate views. Account-scoped repository loading includes the primary fund and every configured subfund without allowing identical fund names from another account to enter the cache.

The accounting cache contains accounting transaction facts. Intern accounts use donation/donor and Home summary caches, but intentionally bypass accounting fact and account-balance caches.

Each bounded split cache provides:

- Normalized account keys.
- Single-flight loading so concurrent requests for the same key share one load.
- Bounded storage of up to 64 entries and approximately 64 MB.
- Least-recently-used eviction.
- In-flight load cancellation when the cache is invalidated.
- Protection against a stale in-flight load repopulating the cache after invalidation.

Loaders project only reusable facts. Feature services project page-specific DTOs per request. Fact caches are populated by user-facing reads and interaction-triggered account warmup, not by central startup/recovery/import summary rebuilding. Home post-render warmup checks both authoritative entries and loads only missing broad-window entries. This is account-level broad-window caching, not retention of only the exact rows already viewed; the existing non-admin related-account prefetch described below remains in place.

The shared standard window is January 1 of the previous calendar year through the current date. Requests outside that window use two bounded singleton user-scoped overflow caches:

- `IUserDonationDataCache` / `UserDonationDataCache`
- `IUserAccountingDataCache` / `UserAccountingDataCache`

A request wholly outside the standard window uses only relevant user-overflow coverage; it does not load an unrelated shared window. A request overlapping the standard window loads or reuses that account's broad shared entry and supplements only uncovered outside segments.

Overflow keys include user ID, account/domain identity, and generation; the date range is stored as mergeable coverage within the entry rather than as part of the key. Each domain cache allows up to 256 stable user/account keys globally, while each key retains at most three merged historical coverage segments. Overlapping or adjacent requests reuse and extend the same entry, so a user normally has one entry per account/domain rather than one entry per request. Overflow data is populated only for dates outside the shared window, remains reusable until LRU eviction or logout, and is never used as a substitute for authorization. Requests combine shared facts, that user's existing overflow facts, and only still-missing database ranges, then deduplicate by record ID. Concurrent callers share one load: cancellation of an individual waiter does not cancel the shared factory, while user/global invalidation cancels matching factories and fences their results so stale data cannot be inserted after invalidation. In-flight cleanup is identity-safe, so an older waiter cannot remove a newer load for the same request. User transitions call `IUserScopedCacheInvalidator.RemoveUser`; import invalidation prunes stale overflow generations.

Donations and Expenses page-data reads also invoke scoped `IUserOverflowWarmupService` after current authorization and account resolution. For the selected dates strictly outside the standard window, it loads donation and accounting facts together through `IAccountFactDataService`, reusing each domain's existing user-overflow coverage and loading only its missing segments. A wholly historical or future selection is not widened to the standard-window boundary. No out-of-window monetary rows are inserted into the shared standard-window caches, and the counterpart's standard window is not loaded merely to prefetch an outside range. Intern accounts remain donation-only.

The requested page read and overflow warmup run concurrently and are awaited in the same service scope; there are no detached tasks using disposed request/circuit services. The first out-of-window request may therefore wait for the other domain, but later navigation can reuse both. Prefetch failures are logged separately without replacing a successful requested result with an error or fabricated values; subsequent requests can retry missing coverage. Normal requested-read failure handling remains unchanged. This pairing is explicit on Donations/Expenses page-data paths, not automatic on low-level accounting reads: lifetime balance and Home anchor calculations must not trigger speculative donation-history loads. Existing overflow capacities, generation fencing, cancellation, and logout/LRU eviction remain unchanged; these user-scoped caches have no fixed time-to-live.

Donation overflow warmup also hydrates current donor contacts through `IDonorContactHydrationService`, so expense-first navigation can reuse the contact projection on Donations. Contacts retain their existing separate cache ownership and invalidation; they are not duplicated in monetary fact entries.

`DonationCacheRecord` stores donation facts and donor identity only. Current email, phone, and address values remain in the separate `IDonorContactCache` projection.

All bounded account-scoped AccountingData reads use the accounting cache, whose loader calls `IExpenseReadRepository.GetAccountingDataForAccountAsync`. The query matches the account's `AccountingClass` or `AccountNumber` and applies the broad cache date range. Shared accounting, user-overflow accounting and balance keys normalize a missing accounting class to an empty key while retaining AccountId and their generation/coverage dimensions; repository matching is unchanged. `IAccountFactDataService` is the only asynchronous fact-loading boundary for `AccountCalculationService`; normal calculation calls require the authenticated user ID. It filters cached records to the requested inclusive range. If a request extends outside the broad window, `AccountFactDataService` loads only uncovered date segments into the user-scoped accounting overflow cache and deduplicates the combined facts by record ID. `ExpenseService` uses this single fact-data boundary for all expense, transfer, and summary projections.

Home donation totals use `IAccountCalculationService.CalculateDonationTotalsAsync` or its preloaded-data equivalent. Normal asynchronous calculations require the authenticated user ID and consume facts supplied by `IAccountFactDataService`; derived-cache rebuilds use the pure preloaded-data methods. For normal accounts, the calculation consumes cached donation facts and derives the primary-fund plus merged-subaccount totals in memory; separate subaccount totals remain distinguishable. If the requested range extends outside the broad cache window, cached and repository donation rows are combined and deduplicated. Intern donation queries use the exact source ID, never a shared Fund or display name.

Donation and donor account paths use the same boundary. `DonationService` and the account-specific `DonorService.GetDonorSummariesForAccountAsync` path reuse compact donation facts for authorized normal accounts and filter donations in memory for narrower ranges and selected primary, merged, or separate subaccounts. Legacy account-selection/read members named `InternName` carry the opaque, case-sensitive `InternSourceId` through `AccountFactDataService`; display labels remain separate. Donor detail/current contact projections remain separate. See [intern behavior](../src/Cya2.Web/docs/INTERN_ACCOUNT_BEHAVIOR.md).

Current donor contact values are hydrated through `IDonorContactHydrationService` before both `DonationRowDto` and `DonorSummaryDto` projection. The hydrator uses the generation-aware `IDonorContactCache`, batch-loads cache misses through `IDonorContactReadRepository`, and caches empty contact results so donor selection and contact display do not require click-time queries. This applies equally to repository-loaded records and records filtered from authoritative donation facts. `DonationReadRepository` therefore selects donation facts and donor identity only; it does not duplicate the current contact projection with correlated `DonorContacts` subqueries.

The donation page keeps donation rows focused on transaction data and identifies donors by authoritative `DonorId`. `DonationDataDto.DonorContacts` contains one current contact projection per donor ID. `Donations.razor` uses that map for local donor dialogs and never resolves a donor by display name when an ID is available. The duplicated contact fields have been removed from `DonationRowDto` and `DonationSnapshot`; raw `DonationRecord` contact fields remain as mutable hydration targets and for current-contact summary/export compatibility.

`DonationDataDto` records the donations generation and donor-contact generation used to build its rows and contact projection. It is a request projection, not a persistent cache entry. Covered normal-account requests reuse authoritative donation facts, while unsupported scopes use repository fallbacks. Broad cache windows remain eligible for narrower requests.

On a direct Home load, the dashboard requests one broad donation window covering all displayed periods. The account-total repository query returns the primary fund and merged subaccounts in one database query; Home derives the month, year, and visualization totals from that data in memory. This avoids one query per period or per fund without changing the separate-subaccount rule.

The Home selected-date card loads on initialization, account changes, Apply, and Retry. After validating current account access, it uses this priority:

1. If the inclusive calendar dates exactly match one of the four current-generation `HomeSummaryCache` periods, copy that summary's totals and balances without loading financial facts. The selected-date label and subfund dictionary are independent copies; the shared summary is not modified.
2. Otherwise, filter existing shared broad-window facts and that user's overflow facts, including data requested on another page. Reuse cached numeric balances or a valid Home balance anchor for opening/closing balances. An end-of-day anchor needs adjustment facts only after the earlier endpoint through the later endpoint; equality requires no fact load.
3. Query financial repositories only for missing fact or balance coverage. A covered period is not widened to the end of the year. Cached period transactions alone cannot establish a lifetime opening balance; missing historical coverage must still be loaded.

Cache hits do not bypass current authorization/context checks, which may still require database access. Intern summaries follow the same summary-first and demand-driven donation-cache rules, with exact source-ID queries and no accounting/balance-cache reads. Load failures propagate to the card's visible error and Retry state rather than producing fabricated zero totals.

`AccountSnapshotWarmupService` warms the authoritative donation and accounting fact caches before derived-cache warming. A hit in one cache does not imply a hit in the other; intern accounts warm donation facts and derived summaries/warnings without accounting facts or account-balance entries.
Warmup requests for the same account are single-flight across initial loading and account selection: an active warmup is joined before an existing snapshot is used to start derived-cache warming. This prevents concurrent Home requests from duplicating derived cache loads.

`FinancialSummaryDto` values are stored in the bounded `HomeSummaryCache` as four standard summaries per account and calendar period. Normal keys use account/fund identity; intern keys use the actual account ID and exact intern designation, donation/metadata generation, year and month, without accounting or fund identity. Central warmup and live Home reads use the same key and account metadata, including overhead, so warmed intern summaries are reusable without sharing account-specific calculations. `CacheRebuildService` is the single application-level rebuild owner invoked by startup and database invalidation through `AdminCacheWarmupCoordinator`; it coordinates Admin preload/Overview, normal summaries, and intern summaries. Donation-only invalidation advances the donations generation and removes stale donation facts, donor summaries, missing-gift results, balances, and summary entries. Accounting-only invalidation advances the accounting generation and removes stale accounting facts, balances, and affected normal summaries.

`CacheRebuildService` partitions intern accounts before bulk normal-fund and accounting reads and normal summary warming. It loads intern donations by exact `DonationData.InternSourceId` independently, then warms each intern's summary and missing-gift alerts using only that intern's rows. Temporary bulk facts cover both Home summary periods through current-month end and the Admin Overview UTC trailing-year range; this includes future-dated records inside the displayed month. Overview rebuild and fallback retain intern rows with exact-source-ID donation totals and zero accounting balance, without populating accounting balance caches. Single and bulk intern queries use binary comparisons/collation; Fund is not used for intern donation selection. The builders use one transient `CacheRebuildData` context to populate derived caches, never the authoritative fact caches. The completion log explicitly distinguishes derived-cache rebuilding from fact retention.
On non-admin Home initialization, the warmup coordinator loads the default account plus up to four non-default accounts, or up to five accounts when there is no default. Admin initial warmup stops after the default account. Selecting an account while non-admin preload is running prioritizes that account but does not cancel the remaining automatic preload.

The cache data-version monitor runs in the host as a background coordinator, but it reads source-data markers through `ICacheDataVersionProvider`. The MySQL implementation, including table-marker SQL, is owned by Infrastructure so database mechanics do not leak into the Blazor host.

Cache invalidation maintains independent generations for donations, accounting, account metadata, donor/contact projections, and authorization while retaining the aggregate generation for compatibility. Donation and accounting cache keys use their respective generations, allowing independent invalidation without rebuilding unrelated fact data.

User-administration transactions invalidate authorization after success and account metadata for intern creation or profile changes. An exception after a mutation is attempted can indicate an unknown commit outcome: create/update conservatively invalidate both domains, and deletion invalidates authorization. Cache invalidation itself is not transactional with MySQL; the UI asks the administrator to refresh and verify before retrying. Invalidation failures are logged without personal values.

Intern account creation, updates and deletion invalidate `AccountMetadata` and `Authorization`, refreshing references, selectors and access lists without rewriting monetary records. Access uses `AccountsUsers`, not an Intern login role. Authorization invalidation explicitly clears `IAdminSharedCache` so Manage Users and account selectors reload without an application restart.

### 2. Derived caches

Donation and expense DTOs are not retained in shared caches. They are projected per request from authoritative fact caches plus user-scoped overflow facts needed outside the broad cache window. A successful cache-only prerender may transfer its DTO once through protected Interactive Server component state; this is initialization handoff, not another cache.
`DonorSummaryCache` and `MissingGiftCache` are bounded, process-wide, generation-aware caches for reusable derived results.

The current registrations are:

| Cache | Lifetime | Typical key/data |
|---|---|---|
| Donor summaries | Singleton | Scope, date range, source generations, summaries |
| Missing-gift warnings | Singleton | Account ID, fund, date range, source generations, warning donors |

Both derived caches expose `InvalidateAll()` and are cleared by `ImportCacheInvalidator`.

## Cache decision matrix

The following matrix records the current implementation contract. A cache's registration lifetime is not, by itself, an authorization boundary; account authorization must be performed by the application service before shared account data is returned.

| Cache | Contents | Scope | Shareable? | Key dimensions | TTL / capacity | Eviction | Invalidation | Authorization check |
|---|---|---|---|---|---|---|---|---|
| Donation/donor facts | Compact donation identity, display, fund, and subaccount facts | Process-wide singleton | Yes, after authorization | Account ID, normalized fund, donations generation, broad window | No TTL; maximum 64 entries and approximately 64 MB | LRU | Donation/metadata generation pruning; rollback and unknown changes clear all entries | Services authorize before shared-cache access |
| Accounting facts | Compact accounting transaction facts | Process-wide singleton | Yes, after authorization | Account ID, accounting identity, accounting generation, broad window | No TTL; maximum 64 entries and approximately 64 MB | LRU | Accounting/metadata generation pruning; rollback and unknown changes clear all entries | Services authorize before shared-cache access |
| Home summary DTO | Four standard Home financial summary DTOs for one normal account or intern identity and calendar period | Process-wide singleton | Yes, after authorization | Normal: account ID and normalized fund; intern: account ID and exact intern source ID; applicable Donations/Accounting/AccountMetadata generation, year, month | No TTL; maximum 256 entries | LRU | Replaced/pruned on financial or account-metadata generation changes; startup and database-update summary rebuild | Dashboard service revalidates current user/account access before projection |
| Dashboard calculation projection | Snapshot rows mapped for dashboard calculations | Request-local | No | Account fund, requested window | No retention | Request lifetime | None; source snapshot generation controls freshness | Dashboard service revalidates context/account access |
| Donation DTO | Presentation donation data | Request-local | No | Request scope and date range | No retention | Request lifetime | None; source snapshot/repository data is reloaded as required | Donation service authorizes before reads |
| Expense DTO | Presentation expense/accounting data | Request-local | No | Request scope and date range | No retention | Request lifetime | None; source snapshot/repository data is reloaded as required | Expense service authorizes before reads |
| Donor summaries | Derived donor summary rows | Process-wide singleton | Shareable after authorization | Scope, start date, end date, donation/contact/authorization generations | No TTL; maximum 256 entries | LRU | Central invalidator and generation mismatch | Donor service authorizes before cache access |
| Missing-gift warnings | Filtered missing-gift donor summaries | Process-wide singleton | Shareable after authorization | Account ID, fund, start date, end date, donation/contact/authorization generations | No TTL; maximum 256 entries | LRU | Central invalidator and generation mismatch | Donor service authorizes before cache access |
| Account balance | Cumulative balance through an as-of date | Process-wide singleton | Yes, after authorization | Account ID, accounting class, account number, balance adjustment, generation, as-of date | No TTL; maximum 256 entries | LRU | Domain-specific changes prune stale generations; rollback and unknown changes clear all entries | Home/Admin authorization occurs before balance access |
| Account metadata | Account and subaccount metadata used by admin preload | Process-wide singleton | Yes for administrative reads | Account ID, account-metadata generation | No TTL; currently populated for all accounts during admin preload | Explicit invalidation | Central invalidator and generation mismatch | Must not replace user account-membership authorization |
| Fund references / selector access | Full account reference metadata plus assigned user IDs | Process-wide singleton | Selector filtering only | Account metadata and authorization generation | No TTL; one generation-wide snapshot | Generation replacement; central invalidator | Account metadata or authorization changes; full invalidation | Cached access filters the selector only; selection and financial data services revalidate current access |
| User account context | Account metadata and accessible account list | Process-wide static cache partitioned by user | No direct cross-user sharing | User identity, account-metadata and authorization generations, current role/viewer state | No TTL; maximum 256 entries | LRU | Account metadata/authorization generation changes and explicit per-user removal | User is re-resolved from the database and role/access state is compared before a cached context is returned |
| Selected account | UI selection only | Process-wide memory cache partitioned by user | No financial data sharing | User ID | 24-hour absolute expiration | Memory-cache expiration | Explicit user removal; process restart | Selection is only a preference; selected account is resolved against current accessible accounts |
| Selected date range | UI date-range preference only | Process-wide memory cache partitioned by user | No financial data sharing | User ID | 24-hour absolute expiration | Memory-cache expiration | Explicit user removal; process restart | Not authorization-sensitive |
| Import preview | Temporary uploaded preview and ownership metadata | Process-wide singleton | Never shareable across users | Preview ID, authenticated owner, import type | Maximum 15-minute retention with bounded preview capacity | Expiration/capacity cleanup | Removal after import, failure, abandonment, or expiration | Owner and current administrator authorization are required |
| Import progress | Temporary import status and progress | Process-wide host service | Never shareable across users | Progress ID, authenticated owner | Maximum 15-minute retention for terminal/abandoned records | Expiration/cleanup | Completion, failure, abandonment, or expiration | Owner and current administrator authorization are required |

### Shared date-range selection

Home (including the Admin Account Summaries dialog), Donations, Donors and Expenses use the same applied per-user date range and preset. The active circuit's session state is authoritative during navigation; applying a selection also writes the per-user memory cache. On hydration, the cached preference is copied only when the session is missing a start or end date. Session state is reset when the user changes. If no selection is available, the default is This Month. Unapplied custom date edits are not the shared selection.

This Month means the first through the last calendar day of the current month on all selectors, matching Home's current-month card. The default selection can therefore reuse that cached summary without querying financial facts, including on first login after central recovery warmup. Existing saved/custom dates remain unchanged. This Year still ends on the current date; Home's fixed current-year card still ends at current-month end. Month-end requests that do not match a cached summary use existing fact coverage and load any genuinely missing future dates into user overflow rather than extending the shared standard window.

The preference cache defaults to a 24-hour absolute expiration and is lost on process restart; writing an unchanged range does not extend its expiration. It contains only the selection, not financial data or authorization. Financial services must still check access and use their normal generation and coverage rules. Switching accounts preserves the selected dates and reloads the selected-account results.

Home and Donors hide failed or superseded page results and offer Retry for the requested account and applied dates. Failed account-context/dashboard loads propagate rather than becoming successful empty results; incomplete charts and inaccessible custom summaries are not returned as financial data. Retries still use the normal authorization, generation and snapshot-coverage rules. An error does not evict shared financial caches or change their freshness policy.

Browser-session logout, revocation, 15-minute idle expiry and four-hour absolute expiry remove the selected-account and date-range preferences. These caches are per-user, so another device can lose its preferences without losing authentication. Tab resume state is cleared rather than automatically restoring the prior route/account/date after sign-in. The Web `BrowserSessionStore` is a separate, process-local authentication registry, not a financial-data cache: activity alone extends its idle deadline, not background polling or cache warmup. Its loss on restart fails closed and requires a new sign-in. Shared financial facts and derived caches are not evicted on logout; normal authorization remains required on every read. See [session policy](SECURE_DATA_PROTECTION_IMPLEMENTATION.md#activity-and-timeout-behavior).

Home synchronizes its custom summary and visualization selection, while its four fixed month/year cards retain their own periods. Monthly visualization donation and expense totals respect the selected range, including partial first and last months; normal-account balance points are cumulative as of each displayed period end. All Dates is available across these pages; Donors retains its unfiltered query for that preset rather than restricting results to the preset's nominal dates.

Shared, overflow and rebuild fact queries include the entire selected calendar end date, including records with a time on that day. Fact-cache keys and authorization checks are unchanged.

### Current cache gaps and follow-up requirements

The matrix documents current behavior, not a claim that every cache meets a future target architecture. Freshness/capacity configuration, non-personal cache counters and authorization/invalidation coverage are tracked under [production backlog C01/C06](PRODUCTION_REVIEW.md#c--ongoing-operations-and-measured-improvements). No-TTL caches require capacity/generation tests; a TTL or expiration test is appropriate only if an explicit freshness policy is introduced.

`AccountMetadataCache` is intentionally an administrative preload cache. It does not replace the authorized account-membership query used to build `UserAccountContext`; cached metadata must never be treated as proof that a user may access an account.

Admin overview balance totals are published to the shared account-balance cache as numeric cumulative values; Home can reuse exact as-of balances without caching the transaction result lists.

These changes must preserve central invalidation and broad snapshot reuse for narrower contained date ranges.

`DonorSummaryCache` is the cache-aware boundary for the Donors page. Donor summaries are keyed by scope, requested date range, and donation/contact/authorization generations. Fact-backed and account-selection All Dates scopes include the authoritative `AccountId`, the exact, case-sensitive intern source ID (when present), and the selected funds signature; All Dates uses MinValue/MaxValue calendar bounds. Sharing a fund must never allow one account's or intern's summary to satisfy another account's request. Generic repository-backed fund queries retain their separate fund-only scopes. Source IDs remain opaque; cache scopes and single-flight locks do not fold their case. `DonorService` performs a cache lookup before entering the per-request single-flight query lock, then checks again after acquiring the lock so concurrent requests do not duplicate repository work.

Within `src\Cya2.Application\Donors`, `DonorService` owns fact loading, current-contact hydration and cache orchestration. Its internal `DonorSummaryBuilder` owns identity-based aggregation, per-fund frequency/missing-gift calculations and display/contact formatting over the supplied rows. The builder does not query repositories or own a cache; on-demand and warmup paths use the same aggregation rules.

`MissingGiftCache` stores the already-filtered Home warning result, keyed by account identity, fund, requested date range, and source generations. Central `CacheRebuildService` populates it from the shared `CacheRebuildData` donation snapshot using the Home six-month warning range, bounded concurrency, and the same donor-summary/missing-gift rules used by on-demand requests. Normal accounts use their selected account rows; intern accounts use exact-source-ID rows. It is invalidated by `ImportCacheInvalidator` together with the other shared caches.

For central startup, database-recovery, and post-update rebuilds, `DonorService.WarmMissingGiftDonorsFromDataAsync` classifies the complete deduplicated date scope before hydrating contacts. The latest donation date in that complete scope remains the missing-gift freshness anchor. Contact hydration receives only rows for actual warning donors with positive donor IDs, rather than all donors represented in the six-month window. No contact load is performed when no warning donor has a valid ID. Minimal warning DTOs, including an empty result, are cached; this path does not populate the general donor-summary cache.

This restriction applies only to central warmup. Existing default/selected-account and non-admin 4–5-account precaching through `AccountSnapshotWarmupService`, along with user-facing donor/donation contact hydration, remains unchanged. Those paths may legitimately cache contacts for non-warning donors. Central warmup does not evict previously user-loaded contacts. Financial-summary regeneration, Accounts Overview, authorization checks, invalidation, and database-unavailable limited mode are unchanged.

Dashboard diagnostics identify authoritative fact-cache hits, misses, and loads. Dashboard service logs also identify whether a request used the complete cache-backed path or the summary-direct path.

The Donations page obtains its request projection from `DonationService`. `DonationService` uses `IAccountFactDataService` as its single authoritative donation-fact boundary, combining shared broad-window facts with user-scoped overflow coverage and filtering the returned facts in memory for the selected subaccount. It does not maintain a presentation DTO cache or duplicate snapshot/repository orchestration.

The normal request method still performs the generation-aware cache lookup and routes misses through the donor-summary path, allowing the shared donation fact window and user-scoped overflow coverage to serve narrower reporting ranges. Missing-gift freshness is determined while summaries are built from the loaded dataset; Home does not independently inspect donation data or apply a second freshness rule.

The Donors UI prepares the cached summary rows once after loading by populating `DisplayName`, `DisplayAddress`, and `FrequencyLabel`. The grid uses property-only columns for these values rather than repeating formatting logic in cell templates.

### 3. Dashboard projections

`FinancialDashboardService` uses `IAccountFactDataService` and the authoritative donation/accounting caches, then maps the resulting facts into `DashboardAccountCacheData` for the duration of the calculation. The projection is not retained as a separate scoped cache. The former combined account snapshot cache and loader have been removed; dashboard calculations no longer depend on that duplicate cache path.

Within `src\Cya2.Application\Reporting`, `DashboardSummaryBuilder` assembles summaries and as-of balances from supplied facts. `DashboardVisualizationBuilder` builds authorized monthly series using the existing account context/calculation services and the dashboard service's cached balance calculation. `FinancialDashboardService` retains summary/fact-cache loading, generation keys and warmup orchestration. These internal collaborators introduce no additional caches or DI registrations and do not change cache coverage, lifetimes, invalidation or database-unavailable behavior.

### 4. Account-context cache

**Primary type:** `UserAccountContextService`.

The service maintains a process-wide cached account context keyed by user identity. The context includes account metadata such as:

- Default account.
- Fund name.
- Accounting class and account number.
- Overhead.
- Soft-credit settings.
- `BalanceAdjustment`.

The cached context also stores the cache generation. When the global generation changes, the service reloads the user and account metadata instead of returning the old context.

This is important because a refreshed donation or expense snapshot alone does not refresh stale account metadata.

The process-wide context cache is bounded to 256 entries with LRU eviction and has no time-based expiration. It uses only account-metadata and authorization generations because donation and accounting changes do not alter the accessible account list. The service still re-resolves the user and compares the current role/viewer state before returning a cached context; the cache is not an authorization boundary.

### 4a. Fund reference and selector-access cache

**Primary types:** `FundReferenceDto`, `IFundReferenceCache`, and `FundReferenceService`.

The fund-reference cache stores complete account selector metadata together with the user IDs assigned to each account. It is populated through bulk account and access reads; intern source IDs and display names come from explicit account metadata, not donation-name discovery. It is reused by `UserAccountContextService` so normal account-selector construction does not issue per-user account-list queries. Admin account preload maps these cached references into `IAdminSharedCache` instead of querying Accounts again.

The assigned user IDs are only a selector-filtering hint. `AccountSelectionCoordinator` revalidates the selected account against current authorization before warming or loading account data, and the financial services continue to authorize before returning data. Account metadata and authorization mutations advance the relevant generations and invalidate the reference cache.

### 5. Admin preload caches

**Primary types:**

- `IAdminPreloadService` / `AdminPreloadService`
- `IAdminRecentAccountSnapshotService` / `AdminRecentAccountSnapshotService`

These scoped services use the generation-aware `IAdminSharedCache` and account metadata caches, separate from the regular authoritative fact-cache path.

`AdminPreloadService` supports bounded popup data such as:

- Account lists.
- Subaccounts.
- Staff data.
- Accounts Overview aggregates.
- Fund References data.

Background central metadata warmup does not load staff. Staff reads revalidate the current administrator before accessing the shared cache; only successful authorized loads are cached, including a genuinely empty result. Failed or unauthorized loads do not populate the cache and a later request can retry. A result loaded against an old generation is not stored under a newer generation.

Accounts Overview remains in its loading state until financial aggregates are available rather than publishing zero-valued placeholder rows. Its fallback aggregate load uses batched accounting and non-intern donation queries, then applies the existing account and subaccount calculation rules in memory. Intern accounts retain their exact-source-ID donation query path and zero accounting balances.

For non-admin users, the initial account warmup can warm the configured default account plus a bounded set of recent non-default accounts. For Admin users, the initial warmup stops after the configured default account; it does not automatically warm additional accounts. Explicit account selection may still warm the selected account on demand.

Admin preload data must not be used as a reason to warm every account at startup.
The Admin page prioritizes account, staff and subaccount data needed by its controls, renders those collections, and only then starts default-account and admin preload warmups. Financial loading must not block the first interactive response. Overview fallback uses bulk donation/intern/accounting reads rather than per-account repository loops; the separate `AccountSnapshotWarmupService` limits account warmups to two concurrently. Preload timing and item counts distinguish cold-load latency from cache reuse.

### Fund References

`AdminPreloadService.GetSubAccountsAsync` reuses the shared Admin cache and populates the per-account metadata cache. The Fund References dialog builds lightweight display rows from cached primary accounts and subaccounts. Merged and separate subfunds inherit Class, Fund Num and Overhead from their parent by `AccountId`; cached entities are not modified. These display rows are not added to primary-account selector references, and opening the dialog introduces no separate repository loader or cache.

Account/subaccount writes and account imports invalidate `AccountMetadata`, so subsequent rows reflect parent edits, reparenting and deleted subfunds. Account projections no longer carry the unused `OtherFunds` flag; additional-fund relationships remain in `SubAccounts` by `AccountId` and `Kind`.

Admin rollback completion displays warnings separately from success and explicitly identifies partial committed changes. Partial and uncertain outcomes request invalidation even if the overall rollback result is unsuccessful; cache-refresh failure does not reverse committed database work.

### Database availability recovery

Central cache creation is queued after application startup when the initial database probe succeeds. If the probe fails, the application remains in limited mode and the availability monitor continues checking the database. When the monitor later reports a connected state, the application enables MySQL loading and queues the same central warmup. The warmup coordinator rejects overlapping requests, so a recovery transition cannot create concurrent rebuilds.

## Invalidation architecture

### Central invalidation coordinator

**Primary types:**

- `IImportCacheInvalidator`
- `ImportCacheInvalidator`
- `ICacheInvalidationVersion`
- `CacheInvalidationVersion`

`ImportCacheInvalidator.InvalidateAll()` is the central application operation for invalidating account-derived data. It:

1. Clears shared and user-overflow fact caches, donor summaries and missing-gift results.
2. Clears current donor contacts, account metadata, Admin shared data and selector references.
3. Advances all domain generations and the aggregate generation.
4. Clears numeric balances and Home summaries.
5. Requests one coordinated central rebuild through domain invalidation.

The donor-contact cache is also cleared during central invalidation. The next donor or donation projection therefore reloads current contact values rather than retaining contact fields embedded in older derived DTOs.

Advancing the generation causes:

- Derived cache keys to observe the new source generations.
- Cached user account contexts to reload current account metadata and access lists.
- New fact requests to use fresh data.

### When to invalidate

Call the central invalidator after every successful operation that changes data consumed by account or dashboard views, including:

- Donation imports.
- Accounting imports.
- Rollbacks.
- Primary account creation, update, or deletion.
- Subaccount creation, update, or deletion when the change affects displayed account data.
- Changes to account metadata such as `BalanceAdjustment`, `Overhead`, accounting class, account number, fund name, or access-related metadata.

### Mutation-to-cache dependency map

| Mutation | Invalidation domain | Central rebuild behavior |
|---|---|---|
| Committed donation import; uncertain donation publication | `Donations` and `DonorContacts` | Clears current contacts and derived donor/warning results, prunes donation, balance and Home summary generations, then rebuilds Admin Overview and Home summaries from one bulk snapshot. |
| Committed accounting import; uncertain accounting publication | `Accounting` | Prunes accounting, balance and Home summary generations, then rebuilds Admin Overview and Home summaries from one bulk snapshot. |
| Rollback success, partial committed changes or uncertain outcome | All domains | Clears shared/overflow facts, current contacts, derived/metadata/reference caches and requests a central rebuild; the overall result need not be successful for committed changes to require invalidation. |
| Account or subaccount create/update/delete, including `BalanceAdjustment` | `AccountMetadata` | Invalidates account metadata and Admin shared caches, prunes donation/accounting facts plus balance and Home summaries, then rebuilds metadata, Admin Overview, and Home summaries. |
| User profile, account-access, create, or delete | `Authorization` | Advances authorization/context generations and invalidates selector-reference data; it does not rebuild financial facts because user changes do not change donations or accounting. |

The application write services issue these invalidations after successful database writes or conservatively on uncertain outcomes. The standard Admin upload handler does not invalidate all caches merely when work is queued. UI components may refresh their local view state afterward, but cache correctness does not depend on a particular Blazor page calling the invalidator. Authorization changes must still be revalidated at financial-data access boundaries.

Invalidate only after the database operation succeeds. Do not invalidate for a failed operation unless the operation may have partially changed the database and the failure-handling design requires it.

## Lifetime, restart, and limited-mode behavior

All caches documented here are in-process memory caches. They are lost on application restart, deployment, process recycle, or host replacement; no cache contents are persisted in browser storage or the database. A restart therefore repopulates data through the normal authorization and database paths.

When the database is unavailable, the startup probe and availability monitor place the application in limited mode. Cache services must not turn a database outage into an application-startup failure or unbounded retry/cache growth. Existing cached values may be used only where the surrounding service permits it; new database-dependent loads remain subject to the database guard.

Cache logs may record non-personal counts, ranges, generations, durations, and cache outcomes. They must not record donor names, the `DonationData.Fund` value, raw donor/accounting rows, uploaded workbook values, or credentials.

## Date-range and snapshot rules

The shared snapshot represents a broad supported date range. A narrower request may use that snapshot when the requested range is fully contained within the snapshot range.

The UI does not need to select a special canonical date-range label. The decision is based on date containment.

Donation and accounting fact queries include the full calendar end date by using its final tick as the repository upper bound; in-memory date filters compare calendar dates inclusively. This preserves the UI's inclusive semantics for `DATETIME` rows while retaining broad-window cache reuse. The maximum representable date is handled without overflowing.

Correct behavior:

- Load the broad snapshot once.
- Filter its immutable values in memory for narrower contained ranges.
- Reuse the snapshot for repeated requests for the same account.
- Preserve repository/session-cache fallbacks for ranges outside snapshot coverage or unsupported request shapes.

Do not require the selected UI range to equal a special canonical range before using a snapshot.

## Historical balance anchors

Home's four-period summary and Accounts Overview cumulative balances require accounting history from the beginning of the ledger, not just the donation/reporting window. Central rebuild and the overview fallback bulk-load accounting from `DateTime.MinValue` through their reporting end date, including rebuilds that do not warm Home summaries. A cold Home summary load reads the same full accounting history through its summary end date directly via the accounting loader. These historical rows are transient calculation inputs: only the resulting presentation DTOs and numeric as-of balances are retained, and lifetime rows are not inserted into or substituted for the bounded shared accounting fact cache. The shared fact window and the overview's special UTC trailing-period range remain unchanged; the overview still filters its balances to its own end date even when rebuild inputs extend through Home's month-end. `BalanceAdjustment` is added once to the signed cumulative accounting total.

Home summary balances use the existing inclusive, end-of-day balance convention. The prior-year starting balance includes signed accounting through December 31 two years ago plus the account adjustment once. When a generation-matched Home summary is cached, that balance is the earliest end-of-day anchor (the day before the prior-year period begins). The anchor balance is then moved forward or backward using the existing accounting classification and signed-transaction rules; `BalanceAdjustment` is not applied a second time. If no cached anchor exists, the existing forward calculation path remains the fallback.

Anchor lookup and summary creation share the same account identity, calendar year/month, and domain-generation key (Donations + Accounting + AccountMetadata for normal accounts; Donations + AccountMetadata for interns). The global invalidation counter used by the numeric balance cache is not a Home summary generation. This prevents a generation-key mismatch from bypassing the historical anchor on custom-range reads. Intern summary balances remain donation-only and do not load accounting history.

## Page usage guidance

### Donations

Use the account snapshot for the supported selected-account range after authorization. Derive the requested date range from the immutable snapshot where possible. Preserve existing fallbacks for unsupported ranges, explicit subaccounts, searches, donor-specific queries, and other paths not represented by the snapshot.

Donations and Expenses enable non-streaming Interactive Server prerendering. Their optional `ICachedDonationService` / `ICachedExpenseService` capabilities reuse the same feature projections but only read existing account-context and financial coverage; Donations additionally requires current cached donor contacts. Fresh user and AccountId access checks may query the database, but prerendering never populates context, fact, overflow, or contact caches and never starts paired overflow prefetch. Missing or stale coverage produces the existing loading shell; the normal load runs when the component becomes interactive. Broad shared coverage serves narrower selections, while selected dates outside it must be covered by that user's overflow entries, including future dates in This Month.

Successful results persist only a small server-protected readiness/scope marker, not page DTOs, financial rows, or account lists. Reuse requires the same user, requested/resolved account, subaccount (Donations), calendar dates/preset, aggregate cache generation and current all-account privilege, plus fresh AccountId authorization. The interactive component reads current data again through the same cache-only capability. Missing/evicted cache coverage, invalid state, or a generation change during that read falls back to the normal authorized read. After successful interactive handoff authorization, the existing paired overflow warmup still runs for selected out-of-window dates; it never runs during prerender. Controls are disabled/inert during prerender and enabled after interactive initialization. Subscriptions are disposed with the page. Donation initialization loads and builds its pivot once rather than reloading to persist a default date range.

When protected state is present, `ReportingPageBase<TData>` completes interactive initialization before allowing its first render. This leaves the already-authorized SSR DOM in place rather than replacing it with a loading skeleton during reauthorization/prefetch/cache reads. The interactive component obtains its data server-side only after authorization succeeds. Initialization is memoized so the subsequent normal Blazor lifecycle does not repeat it. A missing handoff retains the ordinary loading-shell lifecycle; stale or denied state still follows the authorized fallback/error behavior.

Development diagnostics enable the Donations/Expenses/Donors page and cache-read service categories plus `UserAuthorizationService`. Logs distinguish prerender vs interactive initialization, `cache-probe`/`handoff`/`normal` responses, context/fact/contact cache misses, authorization query responses, paired prefetch (Donations/Expenses only) and projection phases. Each phase reports its own and cumulative elapsed milliseconds. Page scopes use a random `PageLoadId`, never user/account names or source IDs. `ReportingResponseTimingMiddleware` logs completed HTTP response status/duration for all three routes. The first interactive render acknowledgement is a server/Blazor batch milestone, not a browser-paint measurement. These timings do not remove fresh authorization checks; database timeouts or failed account warmups can still leave an uncached page waiting for the database.

Prerendering applies to direct/full HTTP page loads. Navigation inside an established Blazor Server circuit remains interactive; it does not run an additional SSR pass. Settings remains interactive-only. Cache ownership, capacities, logout behavior, invalidation and database startup/limited mode are unchanged.

### Expenses

Use `IAccountFactDataService.GetAccountingDataAsync` for aggregate, expense-only, transfer-only, and summary operations. It reuses the shared accounting cache for the standard window, filters broad facts in memory, and stores only uncovered custom-range segments in the user-scoped accounting overflow cache. `ExpenseService` then applies authorization and projects the categorized DTOs per request.

### Donors

Use `IAccountFactDataService.GetDonationDataAsync` for the normal account-range path. It combines shared broad-window donation facts with user-scoped overflow coverage, supplies subaccount metadata, and returns date-filtered, deduplicated facts. `DonorService` derives `All`, `Primary`, and valid explicit subaccount selections by filtering those facts in memory, hydrates current contacts, and caches the resulting donor summaries by account/source identity, funds signature, requested date range, and source generations. This does not change broad-window fact reuse for narrower ranges. Preserve repository-backed paths for `All Dates`, donor detail, search, and other unsupported request shapes.

Primary includes the primary fund and its merged subfunds; All additionally includes separate subfunds. Explicit selections accept only separate subaccounts, and invalid selections return no rows. Donor exports revalidate account access and reuse this selection path. Intern selections use an intern-identity cache scope and exact, case-sensitive InternSourceId donation reads rather than display-name or shared fund selection.

Donor IDs are global across funds. Standard donation publication requires the applicable direct Constituent ID or third-party soft-credit recipient ID for non-anonymous rows, with no name fallback. Equal direct and recipient IDs share an identity; anonymous gifts remain isolated from named projections. Summaries group the already-authorized selected donations by shared DonorId, not display name; duplicate names remain distinct. Combined-fund summaries use each fund's latest stored frequency, or classify that fund's selected history when absent: matching frequencies retain their shared label, otherwise the summary displays Mixed. Mixed is summary-only, never a persisted gift classification. Missing-gift checks remain fund-specific, including for Mixed donors, without changing warning-only contact hydration. Summary keys, authorization and precaching schedules are unchanged. Fact caches preserve DonorId and soft-credit metadata; contact caches remain current-state projections keyed by DonorId. Donation publication and rollback invalidate donation and contact generations because replacement can change surviving contact evidence and historical frequencies. Shared identity does not authorize donation access outside the selected account or intern scope.

Donors enables non-streaming Interactive Server prerendering through `ICachedDonorPageService` / `CachedDonorPageService`. This application-layer boundary freshly validates the user and selected AccountId, requires an existing generation-matched user account context, and reads subaccount metadata from the existing metadata or donation-fact caches. It first probes an exact donor-summary entry using the normal selection's scope/key. If no exact dated summary exists, it requires complete shared/user-overflow donation coverage and all required current donor contacts, then uses the same `DonorSummaryBuilder` as normal reads to project the selected rows. Broad facts serve narrower ranges; coverage must also include future dates through month-end for This Month. It never loads repositories (except fresh authorization), populates any data cache, or starts account/paired-overflow warmup. Empty covered results are valid cache hits, not misses.

All Dates retains its unfiltered, repository-backed interactive behavior. Account-selection All Dates summaries now use the authoritative account/source/funds scope with MinValue/MaxValue date bounds, separate from generic fund-only repository summaries; identical fund names or intern source display labels must not allow another account's entry to satisfy the prerender probe. During prerender it can only reuse its exact generation-matched All Dates summary, with complete cached subaccount metadata (or metadata from a cached standard-window fact entry). Partial donation windows must never be presented as All Dates. Intern selection identity remains the exact case-sensitive source ID, never the display Fund.

Successful prerender results use the same protected marker-only `ReportingPrerenderState<DonorPageDataDto>` and guarded `ReportingPageBase<TData>` lifecycle as the other reporting pages. Handoff matches the user, requested/resolved account, initial All subaccount selection, dates/preset, aggregate generation and current all-account privilege, and reauthorizes AccountId before reading current rows through `ICachedDonorPageService`. No donor/contact rows or account lists are persisted. Donors does not introduce paired accounting prefetch during restoration, including for All Dates. The existing SSR DOM stays visible during reauthorization and cache reads; stale, mismatched, evicted or denied state uses the normal authorized load/error path. A cache miss prerenders only the loading shell and loads normally after interactivity. Persistence subscriptions are disposed and late initialization cannot render or register after disposal.

The prerendered grid and contact values are visible, while the enclosing page is inert and date/account/search/column/copy/download controls are disabled. These become active after interactive initialization. Donor selection/search and contact display use the loaded summaries locally; clipboard and Excel downloads remain interactive, and exports retain their independent authorization. Normal account/date changes clear superseded rows and search/contact selection while loading; failures retain no stale donor data and offer Retry. Shared summary cache reads/writes copy donor DTOs and their missing-month lists so per-page display/selection formatting cannot mutate shared entries.

Prerendering still sends rendered donor/contact rows as HTML, so large grids increase the HTTP response size, but not the browser-carried protected state. `DonorsPrerenderingTests.HttpResponse_PrerendersDonorsWithBoundedProtectedPayload` verifies startup with up to 1,000 synthetic donors. Reporting tests likewise cover 1,000 donation/expense rows, and Home tests cover 500 selectable accounts on both routes. `PrerenderPayloadAssertions` serializes the actual BlazorPack `StartCircuit` invocation, including protected state and component descriptors, and asserts it fits the default 32 KB SignalR incoming-message limit. That limit is not increased. No new shared page-DTO cache, history retention, fixed cache TTL, speculative all-account warmup, or browser session policy is introduced.

### Home and Account Summaries

Home and Account Summaries use direct dashboard projections backed by authoritative donation/accounting facts and derived summary caches. Changes affecting account metadata or dashboard data must use the central invalidator. Clearing only Admin preload data or only one fact cache is insufficient.

Routed Home and Account Summaries prerender their initial authorized dashboard and selected-range summary through the existing application services. Warm derived-cache hits can therefore produce useful HTML before the interactive connection starts. Home does not use streaming SSR because the current app boots with `blazor.server.js`, not the streaming-capable `blazor.web.js`; a cold HTTP response waits for the initial data or existing error state. Blazor's server-protected component state carries only a boolean readiness marker, never summary DTOs or the growing account selector list. With this marker, Home finishes fresh authorization and dashboard/custom-summary reads before its first interactive render, keeping the SSR DOM visible in the meantime. It uses the current user's account selection and date range through the existing server-backed services; misses and invalidation follow their normal load/error paths. The marker is not an authorization grant or a new shared cache and does not change fact coverage, cache lifetimes, or invalidation policy. Embedded Account Summaries still load within their existing interactive host. Disposed initialization cannot render or register late persistence.

Home's controls (including retry actions) use their standard disabled styling during prerendering and while initial authorization/data initialization is pending. They become enabled when Blazor's renderer is interactive and initialization has finished, including when a failed load needs a retry. Summary content stays fully visible; readiness is renderer state, not persisted presentation data or a timer.

Missing-gift checks and initial account warmup start only after an interactive render with initialized Home data; neither runs during prerendering. The default account is prioritized first; when that warmup completes, background warmup for the remaining bounded set of recent non-default accounts starts immediately. Warmup must not block the initial Home render, and it must not be implemented with a fixed timer-based delay.

Routed Home reserves the collapsed missing-gift warning row during prerendering, the deferred check, and empty results. The reserved row uses the same localized button markup and spacing as the real warning, but is hidden from sight and assistive technology and disabled until a warning exists. The check does not insert a differently sized loading indicator or collapse the slot afterward. Embedded summaries do not reserve the row by default. Explicit error notices and user-expanded warning details may still increase its height.

For non-admin users, warmup includes the default account plus up to four recent non-default accounts, or up to five accounts without a default. Admin initial warmup includes only the default account. The selected warning date range is passed through the complete derived-cache warmup for every warmed account, including the default; the warning cache is therefore ready when Home computes the alert. Selecting another account awaits that account's warmup, then the coordinator resumes any remaining non-admin background work.

### Admin

The Manage Fundraising Accounts access list is demand-loaded for the selected AccountId through `IAccountAccessListingService`. It displays explicitly assigned non-Admin/Viewer users only, excluding global-access roles even when they have an explicit account link. It does not query all users or add global users to the list. This display rule does not revoke assignments or change Admin/Viewer authorization; the access list remains separate from cached initial staff selectors.

Routed Admin prerenders its initial account, staff, and subaccount selectors through `IAdminPreloadService`, reusing the existing generation-aware caches. As on Home, a cold response waits for initialization because the app uses `blazor.server.js`, not streaming SSR. The interactive circuit freshly authorizes the administrator and requests the lists again through those server-side caches. The lists are not persisted into browser-carried component state, so their size does not inflate the SignalR circuit-start message. A cache miss or invalidation follows the normal preload path. Authorization still performs database reads; cache-backed does not mean database-independent. A failed initialization displays an error with an interactive Retry, keeps editing/import controls disabled, and does not crash the page or change startup limited-mode behavior.

Admin controls use standard disabled states until the renderer is interactive and initial data is ready, including dropdowns, uploads, and rollback. Initial defaults remain Add New; prerendering does not select or persist another account. Account-access details, overview/reference/summary dialogs, file handling, import previews, and rollback remain demand-driven interactive operations. No financial fact warmup for every account is introduced.

Settings remains interactive-only. Its account context is cache-aware, but current user authorization and saved preferences still read the database. Prerendering that editing form would require its own protected handoff and fresh-access validation; simply enabling prerendering would repeat its initialization, as before. Saving settings and changing language remain interactive operations.

Admin selection should be persisted through `IUserSelectionService` when the existing application behavior requires the selection to follow the user to Donations, Expenses, Donors, or Home. Scoped component state alone is not sufficient for cross-circuit propagation.

Admin popup data should use the bounded Admin preload services. Do not preload regular snapshots for every account.

## Rules for adding a new feature

Before adding a new data-loading feature, answer these questions:

1. Is the data account-scoped, user-scoped, date-range-scoped, or global?
2. Is it already present in an authoritative donation or accounting fact cache?
3. Can the feature derive its result by filtering or transforming an existing immutable snapshot?
4. Does the request fit within the authoritative cache date range?
5. Is the request shape supported by the authoritative cache, or does it require a repository fallback?
6. What cache lifetime is correct: singleton, scoped, or no cache?
7. Which account metadata fields affect the result?
8. Which successful mutations make the cached result stale?
9. Does the feature need to participate in `ImportCacheInvalidator`?
10. How will a scoped instance observe global invalidation?

### Preferred implementation pattern

1. Perform authorization before accessing shared cached data.
2. Normalize account and date-range inputs.
3. Reuse `IDonationDataCache` or `IAccountingDataCache` when facts are represented by the corresponding authoritative cache.
4. Use the domain-specific normalized cache key consistently.
5. Derive narrow results from immutable authoritative-cache values when the requested range is contained.
6. Use the existing repository path when snapshot coverage does not apply.
7. Add a cache only when repeated work is demonstrated and the lifetime is safe.
8. Add the cache to centralized invalidation if it can become stale after a mutation.
9. If the cache is scoped, observe `ICacheInvalidationVersion` or use another existing cross-circuit invalidation pattern.
10. Add tests for cache reuse, invalidation, fallback behavior, and authorization.

## Common mistakes to avoid

- Creating a page DTO cache that duplicates the authoritative fact caches.
- Requiring a UI label such as `Canonical` instead of checking date containment.
- Reading shared caches before authorization.
- Adding a singleton cache containing user-specific data without including user identity in the key.
- Assuming a scoped cache is cleared when a singleton cache is invalidated.
- Clearing only Admin preload state after changing account metadata.
- Forgetting that `Home` and Account Summaries use dashboard/session caches in addition to regular snapshots.
- Preloading every account for an Admin user at startup.
- Removing repository fallbacks for unsupported ranges or special selections.
- Serving stale values after successful imports, rollback, or account metadata updates.

## Testing requirements

Every new cached feature should have automated coverage for:

- First request loads the expected source.
- Repeated equivalent request reuses the cache.
- A narrower contained date range uses the broad snapshot when applicable.
- An out-of-coverage or unsupported request uses the fallback path.
- A successful mutation invalidates all affected cache layers.
- A scoped cache reloads after the global generation changes.
- Account metadata changes, including `BalanceAdjustment`, are visible after invalidation.
- Unauthorized users cannot obtain data through a shared cache.

The current regression tests are in:

`tests/Cya2.Application.Tests`

Run them from the repository root with:

```powershell
dotnet test ".\tests\Cya2.Application.Tests\Cya2.Application.Tests.csproj"
```

## Operational validation

When validating a new feature, inspect logs for:

- Authoritative fact-cache miss/load versus cache hit.
- Repository fallback versus fact-cache-derived result.
- Session-cache hit/miss.
- Cache invalidation.
- Cache generation changes.
- Account-context source `db` versus `cache`.
- Donors page initialization and data-load elapsed time, including cache-hit loads.
- Whether a Donors loading boundary is being shown because there is no prior result, rather than because the donor query missed its cache.
- Page, operation, circuit, and scope correlation values.

A performance improvement is not valid if it produces stale or unauthorized data. Correctness and invalidation behavior take priority over reducing database calls.

## Service registrations

Application cache contracts, keys/models, implementations, loaders, invalidation and warmup coordinators live together in `src\Cya2.Application\Caching`. Account fact-access/calculation services live in `Accounts`, Admin overview preload lives in `Administration`, and import orchestration lives in `Imports`. The feature-folder reorganization preserves existing namespaces, DI lifetimes and cache behavior.

The primary cache lifetimes are centralized in:

`src/Cya2.Application/Extensions/ServiceCollectionExtensions.cs`

Current important registrations include:

- `IDonationDataCache` / `IAccountingDataCache`: singleton bounded authoritative fact caches.
- `IDonationDataCacheLoader` / `IAccountingDataCacheLoader`: scoped repository loaders.
- `IUserAccountContextService`: scoped service with process-wide context storage.
- `ICacheInvalidationVersion`: singleton.
- `IDonorSummaryCache`: singleton, bounded and generation-aware.
- `IMissingGiftCache`: singleton, bounded and generation-aware.
- `IAccountMetadataCache`: singleton, generation-aware metadata populated by admin preload.
- `IDonorContactCache`: singleton, generation-aware current-contact projection cache.
- `IAccountBalanceCache`: singleton, bounded as-of balance cache.
- `IImportCacheInvalidator`: singleton.

Review this registration map whenever introducing a new cache or changing cache ownership.
