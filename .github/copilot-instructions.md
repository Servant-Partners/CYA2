# Copilot Instructions

## General Guidelines
This is a .net 10 app that uses blazor, dapper and mysql, radzen components and uses clean architecture. The app is for a small non-profit and allows staff to keep track of their fundraising accounts. Admin users update the db once a day.

- Use Clean Architecture principles and patterns for this app. Offer suggestions to improve the architecture and code quality.
- For shared account snapshots, use the snapshot's broad coverage to serve narrower user-selected date ranges (such as Last Month); do not require the UI range to equal a special canonical range before using the snapshot.
- When changes are made to the caching system update the cache architecture documentation (CACHE_ARCHITECTURE.md).
- When refactoring architecture, preserve the database startup probe and limited-mode behavior; the app must not crash when the database is unavailable.
- When restoring previously working UI behavior, use the repository's Git baseline directly instead of adding new CSS workarounds.
- Prioritize the best long-term data architecture over the smallest short-term change, especially for donation imports and donor/contact modeling.
- AccountId is authoritative for the account relationship. Intern accounts contain donation and donor data only, with no accounting data. Merged subaccounts are semantically part of the primary account and should be combined into the primary reporting data; separate subaccounts remain distinguishable for separate views. Donor All views must combine donations across primary/separate funds and deduplicate donors who give to both, using donor identity rather than listing them twice.
- Intern accounts are non-login accounts identified by AccountKind and the opaque, case-sensitive InternSourceId. Donation lookups must match DonationData.InternSourceId, never Fund or display names. Legacy account-selection DTO members named InternName carry the source ID; display labels remain separate and show '<intern name> (Intern)'. Intern views depend on the selected account, not a login role.
- Deleting accounts removes only configuration/access links, never donations, expenses, accounting transactions, or source evidence. Only upload/rollback processes may modify monetary transaction data.
- Do not log intern names or Fund/SubFund values anywhere, including startup diagnostics; retain only non-personal metadata such as counts, kinds, ranges, and row counts.
- Keep all code comments and primary documentation up to date whenever behavior changes.
- When an agreed implementation plan exists, follow it as the authoritative scope. Do not propose or ask to change the plan without explicitly stating that the suggestion would deviate from the agreed plan and explaining the deviation first.
- Keep tests focused on current supported behavior. Remove obsolete assertions or test portions that only exercise unused legacy code; do not retain them as artificial failures.

## Code Organization
- Keep projects under the existing `src`, `tests`, and `tools` folders in the root `Cya2.sln`; do not create nested source trees or duplicate solutions.
- Group related contracts, DTOs, services, and components by feature within their existing architecture layer; reuse existing implementations before adding new ones.
- Keep files focused on one cohesive responsibility. Aim for roughly 300-500 lines; when a file grows beyond this or mixes responsibilities, extract meaningful components or collaborators rather than merely splitting it into partial files. Avoid arbitrary fragmentation and unrelated rewrites.
- Remove code, dependencies, empty folders, and obsolete references made unused by your changes after checking callers, DI, routes, and tests. Do not retain commented-out implementations or speculative scaffolding. Add benchmarks only for a specific measurement need.

## Data Management
- The Donors and DonorContacts tables are application display projections, not the organization's official donor database. Contact data should be current-state only: each upload must remove contact values no longer present and retain DateCreated plus DateModified, without historical contact rows.
- For CYA2, restricted audit-stream records may include internal numeric user IDs and should have a 90-day retention period. General diagnostic logs must continue to exclude personal values and sensitive account/intern data.

## Database Schema Management
- CYA2 is developing its initial database version. Until production, all schema changes must be incorporated into database/schema/001_InitialSchema.sql, not new incremental migrations; no schema migration history should be recorded during this pre-production development phase.

## Caching Strategy
- Follow the caching strategy described in the canonical docs/CACHE_ARCHITECTURE.md, including its Web/Admin sections, unless the user intentionally changes the current strategy. Ask if you need clarification.

## Tooltip Styles
- Use two semantic tooltip styles throughout the app: an attention/warning style for important instructions users must notice (currently Admin account-creation guidance, red emphasis), and a neutral informational style for optional contextual help.
- Prefer reusable tooltip styling and preserve semantic distinction rather than styling all tooltips identically.

- For CSS and styling, make use of CSS-STYLE-GUIDE.md and RADZEN_OVERIDES.md in Cya.Web/docs

