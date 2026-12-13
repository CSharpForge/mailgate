# Spec: Mailtrap provider adapter

Status: Deprecated
ID prefix: MTR
Owner area: none (removed 2026-12-13)

## Purpose

**Removed on 2026-12-13, at the owner's request.** Mailtrap's free plan allows only one sending domain, and mailgate offers only providers that can send for every site's domain (provider-setup.md PRV-019). The adapter, its webhook receiver and their tests were deleted; this spec is kept so its requirement IDs are never reused. Everything below describes the removed adapter.

Sends one queued message through Mailtrap's Email Sending API (the production sending stream, not the testing sandbox) and translates its answer into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **MTR-001** ~~The adapter MUST POST to `https://send.api.mailtrap.io/api/send` with `Authorization: Bearer <token>`, a normal `User-Agent` header and a JSON body with `from` (the configured sender address and the site's display name), `to`, `subject`, `text` and `html` (each only when not empty) and `reply_to` only when set.~~ (removed 2026-12-13) — tests: manual
- **MTR-002** ~~Any 2xx answer MUST be reported as sent.~~ (removed 2026-12-13) — tests: manual
- **MTR-003** ~~HTTP 429, and a 4xx answer whose error text names a daily, monthly or messages limit being reached, MUST be reported as quota exhausted.~~ (removed 2026-12-13) — tests: manual
- **MTR-004** ~~HTTP 401 and 403 MUST be reported as a temporary failure saying the token, account or sender domain needs attention.~~ (removed 2026-12-13) — tests: manual
- **MTR-005** ~~Other 4xx answers (except 408, 429 and a limit message) MUST be reported as a permanent failure that includes the shortened error text.~~ (removed 2026-12-13) — tests: manual
- **MTR-006** ~~HTTP 408, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **MTR-007** ~~Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API token.~~ (removed 2026-12-13) — tests: manual
- **MTR-008** ~~The adapter MUST refuse to be built without an API token or with an invalid sender address, naming the missing setting.~~ (removed 2026-12-13) — tests: manual
- **MTR-009** ~~Adding `mailtrap` on the Providers page MUST be refused while its API token or the From address is missing, naming the field, and MUST succeed when all are present (provider-setup.md).~~ (removed 2026-12-13) — tests: manual
- **MTR-010** ~~On success the adapter MUST return the first of `message_ids` as the provider message id.~~ (removed 2026-12-13) — tests: manual

## Behaviour and edge cases

- The adapter name is `mailtrap`. It is added on the admin interface's Providers page.
- Mailtrap's free plan allows 4,000 emails per month with 150 per day and 1 sending domain (https://mailtrap.io/pricing/).
  New accounts are also throttled to 150 emails an hour at first.
- Error bodies look like `{"success":false,"errors":["…"]}`. The strings are joined, cleaned and shortened.
- Mailtrap asks for a normal `User-Agent`, as bare requests may be blocked at its edge.
- A 401/403 is temporary on purpose: the owner can fix the token or verify the sending domain.

## Security and privacy notes

Credentials are sent only in the request headers to the provider's HTTPS endpoint. They come from configuration
(environment variable or user-secrets), never from the repository, and are never logged or stored in a message error.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API token, the free limit and window (suggested: 150 a day, 4,000 a month; check Mailtrap's live pricing page), and, where Mailtrap has webhooks, the webhook secret. The From address set on that page must be verified in Mailtrap. Keys are stored encrypted in the database.

## Verification

Nothing to verify: the adapter was removed on 2026-12-13. `ProviderAdaptersTests` checks that it is no longer offered (PRV-019).

## Known limitations

- Not documented by Mailtrap for the API: what a used-up free limit returns (the SMTP text is `535 5.7.0 Monthly messages limit reached`).
  The limit-message detection in MTR-003 is a best guess from that wording and is unverified. The owner should tell us the
  status and text seen when a limit is hit.
- Exact error strings for 400, 401 and 403 are not documented; classification is by status number.
- Whether a verified domain is required on the free plan is not stated in the pages read.
- The free plan allows one sending domain (pricing page), so with per-site From addresses (sites.md SIT-010) list that one
  domain on the provider (provider-setup.md PRV-017).

## Change log

- 2026-12-13: Removed at the owner's request (free plan allows one sending domain; provider-setup.md PRV-019). Every MTR requirement is struck through.
- 2026-12-12: Messages may carry their site's own From address (provider-setup.md PRV-018); noted the free plan's single sending domain. No MTR requirement changed.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-04: Added MTR-010 (provider message id).
- 2026-12-04: Initial spec and implementation (MTR-001 to MTR-009).
