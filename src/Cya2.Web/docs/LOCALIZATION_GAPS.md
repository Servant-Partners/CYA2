# Localization Gaps

Current staged priorities: [Production review](../../../docs/PRODUCTION_REVIEW.md) A09/A14, B07 and C05. Resource parity is not translation-quality or complete UI coverage.

## Resource key coverage

The English and Spanish resource files currently have matching key sets:

- English keys: 288 (verified 2026-11-04)
- Spanish keys: 288 (verified 2026-11-04)
- Missing Spanish keys: none
- Spanish-only keys: none

The Admin upload and progress keys added during the recent localization work now have Spanish equivalents.

## Remaining error-related gaps

Home and Donors load failures now use English/Spanish resource messages with Retry. Failed results are hidden rather than displayed as empty data or zero totals; successful empty donor results are identified separately. Home dashboard, custom summary, chart and missing-gift failures have distinct messages. Reporting-load diagnostics retain exception types, not raw exception messages or personal values. Deployed-browser acceptance remains A14/B07.

The following areas still expose error text that is not consistently represented by localized resource keys. These were intentionally documented rather than changed in this pass.

### Admin page

`Components/Pages/Admin.razor` and `Components/Administration/AdminImportActions.razor` still contain error paths that should be reviewed:

- Initialization and data-loading messages constructed with literals, including messages similar to `Error initializing admin page`, `Error loading accounts`, and `Error loading users`.
- Exception messages appended directly to user-visible text, such as `ex.Message`.
- Rollback availability and execution messages displayed from service-provided `ErrorMessage` values.
- Account, fund, and staff operation messages displayed directly from service results.
- Diagnostic text such as `Debug: LoadAllStaff exception` that should either be removed from the UI or replaced with a safe localized message and server-side logging.
- An internal `Invalid import type` exception message remains hard-coded. This is primarily diagnostic and should normally remain out of the user interface.

### Other components

- `Components/App.razor` is the active router and contains both a hard-coded `Not found` title and English fallback body. Removing the unused alternate router did not localize the active fallback.
- Review DatabaseStatus, Donations, Expenses, AccountsOverviewView, FundReferencesView and UserSettings error paths; raw exception text and English literals remain. Home chart labels/help, Admin forms, NavMenu accessibility labels and service/entity validation messages also need inventory.
- Components that render service-generated errors should distinguish between a localized user-safe message and the underlying exception details. Exception details should generally remain in logs rather than being shown directly to users.

## Recommended follow-up

1. Introduce resource keys for each user-facing Admin operation and validation message.
2. Replace direct exception display with localized, user-safe messages while retaining the exception in structured logs.
3. Localize rollback service result messages at the service boundary or map known service error codes to resource keys in the UI.
4. Review `App.razor` and other fallback/error pages for hard-coded titles and status text.

## Scope note

This document tracks remaining localization work only. It does not change the behavior of error handling, database availability handling, rollback behavior, or limited-mode behavior.
