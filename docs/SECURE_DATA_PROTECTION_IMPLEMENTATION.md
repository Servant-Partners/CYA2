# Secure Data Protection Implementation

> This document describes the current implementation and retains historical validation results where noted. [Production review](PRODUCTION_REVIEW.md) is authoritative for outstanding gaps and acceptance, including deployed-browser session and timeout verification in A08. Timeout clears resume state rather than restoring the previous route, account, or date.

This document records the implementation of Secure Deployment TODO items 5 through 8:

- Upload limits and workbook validation.
- Import preview and progress retention.
- Import ownership and authorization.
- Authentication lifetime, account authorization, and revoked-access handling.

The application is a .NET 10 Blazor Server application using MySQL and in-memory application services.

## Item 5: Upload limits and workbook validation

### Upload policy

The application accepts only the expected Excel workbook format:

- Maximum upload size: **5,120,000 bytes (5,000 KB)**.
- Expected extension: **`.xlsx`**.
- The upload must have the expected OOXML ZIP/package signature.
- The package must be readable as an Excel workbook by EPPlus.
- The workbook must contain at least one worksheet.
- Oversized, incorrectly typed, corrupt, and structurally invalid files receive controlled validation failures.

The 5 MB limit provides headroom over the largest legitimate spreadsheet reviewed while preventing unrestricted upload processing.

### Bounded processing

Upload processing is bounded to protect application memory:

- At most two workbook validation operations run concurrently.
- At most two previews are retained at one time.
- Aggregate retained preview data is limited to 10 MB.
- Upload previews are held in bounded in-memory storage because this is a single-location application with unusually low concurrent upload activity.

Temporary-file or distributed preview storage is not currently required by the deployment model.

### Tests

The implementation includes tests for:

- Files larger than the configured limit.
- Wrong file types.
- Corrupt OOXML packages.
- Valid minimal OOXML workbooks.
- Workbooks without worksheets.

## Item 6: Import data retention and cleanup

### Retention policy

Upload previews and in-memory import progress records are retained for a maximum of **15 minutes** in all environments, including production.

The retention policy applies to:

- Unconfirmed upload previews.
- Completed import progress records.
- Failed or abandoned import progress records.

### Cleanup behavior

Cleanup runs every minute and removes expired records. Terminal progress records may also be removed when the progress dialog closes.

Cleanup is performed when imports complete, fail, or are abandoned so that temporary import data does not remain indefinitely.

### Data handling

Import previews and progress records are temporary operational data. They are not intended to be a historical donor-data store. Diagnostic messages avoid exposing donor values, spreadsheet cell values, or exception details unnecessarily.

### Tests

The implementation includes tests proving that:

- Expired previews are removed.
- Expired progress records are removed.
- Ownership and import type are respected during removal.
- Preview capacity is released after expiration.
- Aggregate preview limits are enforced.

## Item 7: Import ownership and authorization

### Owner identity

Every import preview and progress record is associated with the authenticated internal user who started the operation. Ownership is based on the server-resolved internal user ID, not a user ID supplied by the browser.

The import type is also recorded so that donation and accounting import records cannot be incorrectly reused across workflows.

### Authorization checks

The application verifies the following before sensitive import operations:

- The caller is currently authenticated.
- The caller is currently authorized as an Admin.
- The caller owns the preview or progress record.
- The requested operation uses the expected import type.
- The preview or progress record has not expired.

Cross-user access to previews and progress records is denied. Viewing progress or confirming an import by ID alone is not sufficient authorization.

The same protections apply to direct Blazor service calls, not only HTTP controller or endpoint paths.

Unauthorized access returns a controlled failure rather than exposing whether another user's import record exists.

### Tests

The implementation includes tests for:

- Cross-user preview access.
- Cross-user progress access.
- Cross-user import confirmation.
- Mismatched import types.
- Removed or expired records.
- Direct service-path authorization.

## Item 8: Authentication and revoked-access handling

### Authentication lifetime

Authentication uses the `cya2.auth` cookie with the following policy:

- Absolute lifetime: **four hours**.
- Idle lifetime: **15 minutes**, with a warning and countdown after **14 minutes**.
- Sliding expiration: **disabled**.
- Google login challenge: expires after four hours.
- `IsPersistent`: **false**.
- Cookie security: HttpOnly, Secure, and SameSite=Lax.

The cookie is a browser-session cookie, not a persistent cookie. Browser session-restore features may retain it; closing a tab or browser is not a reliable security expiry mechanism. The server independently enforces idle and absolute expiry.

### Activity and timeout behavior

Trusted clicks/taps, keyboard input, wheel scrolling and touch gestures count as activity. Programmatic scrolling, status/progress polling, cache warmup and running jobs do not. Activity reports are batched at up to one per ten seconds and sent to an authenticated, antiforgery-protected endpoint. The server records receipt time; a client clock or late report cannot revive an expired session or extend the four-hour maximum.

All tabs sharing the app cookie share one server-side session. Activity in any tab keeps it active. Separate browser/device sessions have distinct session identifiers and are not signed out by this session's expiry or logout. Tabs exchange only activity/logout notifications through local storage, never credentials, session identifiers, account selections or financial data. If notifications are unavailable, server-side checks remain authoritative.

The warning offers **Stay signed in** and **Logout**. Ordinary activity or Stay signed in renews the idle deadline only. At the absolute four-hour limit the session cannot be extended. At expiry:

- HTTP cookie validation rejects further authenticated requests, and a circuit handler blocks further authenticated interactive invocations. Neither check records activity.
- Browser status checks run every 30 seconds without renewing the deadline; the countdown checks elapsed wall time every second. Suspended/restored tabs recheck server state before trusting a stale deadline, so activity in another tab is respected. Protected content is hidden while an elapsed deadline is checked, and removed on confirmed expiry or an offline elapsed deadline.
- The browser visits the outage-independent logout endpoint, which revokes the server session and clears the app cookie. Other active tabs receive a logout notification; disconnected tabs are rejected when they reconnect or next contact the server.
- The signed-out page explains inactivity or absolute expiry and requires an explicit **Sign in** action. It does not automatically start Google login. Google itself is not signed out and may not require a password again.
- Selected account/date preferences and old tab resume state are cleared; the previous route/account/date is no longer automatically restored after timeout. Preference caches are currently per-user, so clearing them can reset preferences on another device without ending that device's authentication.
- Already accepted imports/rollbacks are not cancelled by timeout or logout. In-flight server work may finish; authentication is checked again for subsequent requests or interactive invocations. Sign in again to inspect results. Exports already delivered to a client cannot be withdrawn.

`BrowserSessionStore` keeps server-generated session identifiers, user IDs, last activity and absolute expiry in process memory. A 15-second sweep expires sessions and clears preferences even without an active browser; request/circuit checks enforce the exact deadline independently of that sweep. Ended sessions remain non-renewable until their short retention ends (15 minutes beyond absolute expiry). A process restart loses this registry and requires users to sign in again; cookies from before this policy also require sign-in. This follows the application's single-worker constraint, not a distributed-session design.

### Current user and role revalidation

The database is authoritative for current user authorization. Authentication claims are not trusted to expand access after the user has signed in.

The application revalidates the current database user and role before:

- Account selection.
- Dashboard reads.
- Donation reads.
- Expense reads.
- Donor exports.
- Admin page entry.

A missing user record is treated as revoked. An Admin or Viewer role is determined from the current database `AuthLevel` value rather than from a stale claim.

An active Blazor circuit also revalidates the current user every minute. If the user has been deleted or their role has changed, the server session is revoked and the user is sent to the signed-out flow, with no automatic Google challenge. User-store failures are logged and retried, but do not bypass idle or absolute expiry.

### Account-level authorization

Regular-user account access is stored in the `AccountsUsers` relationship table. Before account-specific data is selected or returned, the application checks the current relationship in the database.

This prevents a cached account context or cached data result from continuing to authorize access after an administrator removes the user's `AccountsUsers` link.

Admin and Viewer users can access all accounts according to their current database role. Regular users can access only accounts currently assigned to them.

Revoking one account link does not terminate the user's entire authentication session. The revoked account is denied immediately, while the user may continue to use accounts they still have access to.

### Session behavior after revocation

The current implementation uses two levels of enforcement:

1. **Immediate checks:** Sensitive account selection and account-specific reads revalidate against the database before use.
2. **Active-session polling:** An interactive session monitor checks initially and at one-minute intervals; transient user-store failures are retried. Browser execution and reconnect behavior remain acceptance items (A08).

The implemented session UX after deletion or a role change still needs deployed browser acceptance in A08/B02:

- The session is treated as revoked.
- Browser-session resume state is cleared.
- The user is redirected to the signed-out flow.
- An explicit sign-in action and reauthentication are required.

### Tests and validation

Server-side session, cookie/HTTP and circuit tests exercise idle boundaries, non-renewing polling, antiforgery-protected activity, cross-session isolation, logout revocation and the absolute limit. JavaScript tests use a simulated browser environment for warnings, trusted input, cross-tab notifications, sleep/offline handling and the four-hour cap; they do not replace real-browser acceptance.

Run the Web test project normally and, with Node.js 22+ (or Visual Studio's bundled Node), run:

```powershell
node --test tests\Cya2.Web.Tests\JavaScript\session-timeout.test.cjs
```

The development CI build runs both suites. Verify real Google callbacks, multiple tabs, browser sleep/back navigation, offline/reconnect, warning accessibility and accepted-job completion in the deployed test environment before closing A08.

Focused authorization tests cover:

- Deleted users.
- Current database roles.
- Revoked account memberships.
- Valid account memberships.
- Prevention of stale elevated claims.
- Existing cache invalidation behavior.

Historical validation at the time of this implementation (not the current suite or production evidence):

- Full solution build successful.
- **83/83 application tests passing.**
- `git diff --check` successful.

## Related documentation

- [Production review and consolidated backlog](PRODUCTION_REVIEW.md) - engineering, pre-live acceptance, and ongoing operations.
- `docs/CACHE_ARCHITECTURE.md` - cache sharing, invalidation, and lifetime guidance.
