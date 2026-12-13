# Spec: Mailgun provider adapter

Status: Deprecated
ID prefix: MGN
Owner area: none (removed 2026-12-13)

## Purpose

**Removed on 2026-12-13, at the owner's request.** Mailgun's free plan allows only one sending domain, and mailgate offers only providers that can send for every site's domain (provider-setup.md PRV-019). The adapter, its webhook receiver and their tests were deleted; this spec is kept so its requirement IDs are never reused. Everything below describes the removed adapter.

Sends one queued message through Mailgun's messages API (`POST /v3/{domain}/messages`) and translates Mailgun's answer
into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **MGN-001** ~~The adapter MUST POST to `/v3/{domain}/messages` on the configured region's base address, with HTTP Basic authentication (user `api`, password the API key) and a `multipart/form-data` body with `from` (the site's display name and the configured sender address), `to` (the single recipient), `subject`, `html` and `text` (each only when present) and `h:Reply-To` only when set.~~ (removed 2026-12-13) — tests: manual
- **MGN-002** ~~A display name MUST be reduced to letters, digits, spaces and `. - _ ' &` before being put in `from`; when nothing is left the bare address MUST be used.~~ (removed 2026-12-13) — tests: manual
- **MGN-003** ~~Any 2xx answer MUST be reported as sent.~~ (removed 2026-12-13) — tests: manual
- **MGN-004** ~~HTTP 429 and HTTP 420 (Mailgun's recipient rate limit) MUST be reported as temporary failures, not as quota exhausted.~~ (removed 2026-12-13) — tests: manual
- **MGN-005** ~~HTTP 401 and 403 (invalid key, access denied, unverified domain, unauthorised sandbox recipient) MUST be reported as a temporary failure saying the key or account needs attention.~~ (removed 2026-12-13) — tests: manual
- **MGN-006** ~~Other 4xx answers (except 408, 409, 420 and 429) MUST be reported as a permanent failure naming the HTTP status and Mailgun's `message`.~~ (removed 2026-12-13) — tests: manual
- **MGN-007** ~~HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **MGN-008** ~~Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key.~~ (removed 2026-12-13) — tests: manual
- **MGN-009** ~~The adapter MUST refuse to be built without an API key, with a sending domain that is not a plain host name, or with an invalid sender address, naming the setting.~~ (removed 2026-12-13) — tests: manual
- **MGN-010** ~~The region MUST be `US` (default, `https://api.mailgun.net/`) or `EU` (`https://api.eu.mailgun.net/`), in any letter case; anything else MUST be refused, naming the Mailgun region.~~ (removed 2026-12-13) — tests: manual
- **MGN-011** ~~On success the adapter MUST return the response `id` as the provider message id, without angle brackets.~~ (removed 2026-12-13) — tests: manual
- **MGN-012** ~~Adding `mailgun` on the Providers page MUST be refused while its API key, sending domain and region or the From address is missing, naming the field, and MUST succeed when all are present (provider-setup.md).~~ (removed 2026-12-13) — tests: manual

## Behaviour and edge cases

- The adapter name is `mailgun`. It is added on the admin interface's Providers page.
- Mailgun's free plan allows 100 emails per day and 3,000 per month, with 1 custom sending domain, 1 API key and webhooks
  (https://www.mailgun.com/pricing/). Configure `Limit` 100 and `Window` `Daily`.
- The base address must match the region where the domain was created in Mailgun.
- Mailgun documents no answer for a used-up daily allowance, so none is mapped to quota exhausted; the local count (`Limit`)
  is the guard. A 429 or 420 is a short-term rate limit and is retried.
- A 401 or 403 is treated as temporary on purpose: a wrong key, an unverified domain or a sandbox restriction is fixable by
  the owner.
- The sending domain becomes part of the request path, so it is checked to be a plain host name (letters, digits, dots and
  hyphens) and cannot change the path.

## Security and privacy notes

The API key is sent only in the Authorization header to Mailgun's HTTPS endpoint. It is stored encrypted in the database (provider-setup.md), never in the repository, and is never logged or stored in a message error. Mailgun's webhook
signing key is a different secret (see webhooks.md).

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API key, sending domain and region (US or EU), the free limit and window (suggested: 100 a day, 3,000 a month; check Mailgun's live pricing page), and, where Mailgun has webhooks, the webhook secret. The From address set on that page must be verified in Mailgun. Keys are stored encrypted in the database.

## Verification

Nothing to verify: the adapter was removed on 2026-12-13. `ProviderAdaptersTests` checks that it is no longer offered (PRV-019).

## Known limitations

- Not confirmed from Mailgun's pages: whether the response `id` has angle brackets (both forms are accepted), the status
  for a used-up daily allowance, and whether a free account without a card on file may only send to authorised recipients
  (that would show up as a 403, a key or account problem).
- The AU region (contract only) is not offered.
- Mailgun counts every recipient toward its quota; mailgate sends one recipient per message.
- The sending domain is part of the API address, so Mailgun can only send From addresses on that domain. When sites send from
  their own domains (sites.md SIT-010), list that one domain as Mailgun's sending domain (provider-setup.md PRV-017).

## Change log

- 2026-12-13: Removed at the owner's request (free plan allows one sending domain; provider-setup.md PRV-019). Every MGN requirement is struck through.
- 2026-12-12: Messages may carry their site's own From address (provider-setup.md PRV-018); noted that Mailgun sends only for its own sending domain. No MGN requirement changed.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-12: Initial spec and implementation (MGN-001 to MGN-012).
