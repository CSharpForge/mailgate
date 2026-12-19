# Spec: Resend provider adapter

Status: Implemented
ID prefix: RSD
Owner area: src/Mailgate.Infrastructure/Providers/Resend; src/Mailgate.Api (registration)

## Purpose

Sends one queued message through Resend's email API (`POST https://api.resend.com/emails`) and translates Resend's answer into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **RSD-001** The adapter MUST POST to `https://api.resend.com/emails` with `Authorization: Bearer <key>` and a JSON body with `from` (the site's display name and the configured sender address), `to` (the single recipient), `subject`, `html` and `text` (each only when present) and `reply_to` only when set. — tests: ResendProviderTests
- **RSD-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &` before being put in `from`; when nothing is left the bare address MUST be used. — tests: ResendProviderTests
- **RSD-003** Any 2xx answer MUST be reported as sent. — tests: ResendProviderTests
- **RSD-004** HTTP 429 with the error name `daily_quota_exceeded` or `monthly_quota_exceeded` MUST be reported as quota exhausted. — tests: ResendProviderTests
- **RSD-005** HTTP 429 with any other name (for example `rate_limit_exceeded`) MUST be reported as a temporary failure, not as quota exhausted. — tests: ResendProviderTests
- **RSD-006** HTTP 401 and 403 (missing, invalid, restricted or suspended key, unverified domain) MUST be reported as a temporary failure saying the key or account needs attention. — tests: ResendProviderTests
- **RSD-007** Other 4xx answers (except 408, 409 and 429) MUST be reported as a permanent failure naming Resend's error name. — tests: ResendProviderTests
- **RSD-008** HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: ResendProviderTests
- **RSD-009** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key. — tests: ResendProviderTests
- **RSD-010** The adapter MUST refuse to be built without an API key, naming the missing setting. — tests: ResendProviderTests
- **RSD-011** Adding `resend` on the Providers page MUST be refused while its API key is missing, naming the field, and MUST succeed when all are present (provider-setup.md). — tests: ProviderAdaptersTests, ProviderAdminTests
- **RSD-012** On success the adapter MUST return the response `id` as the provider message id. — tests: ResendProviderTests
- **RSD-013** Domain setup (domains.md) MUST use the optional full-access key (provider-setup.md PRV-020); without it the provider shows "No domain setup key". A domain MUST be found in `GET /domains?limit=100` by `name`, read with `GET /domains/{id}`, added with `POST /domains` `{"name"}` and checked with `POST /domains/{id}/verify` followed by a read. The records MUST be the `records` entries (type, `name` relative to the domain or full, value, priority) except link tracking; the domain is verified when `status` is `verified`. — tests: ResendDomainSetupTests, ProviderAdaptersTests
- **RSD-014** In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with Resend's `message`, never containing a key; cancellation by the caller MUST propagate. — tests: ResendDomainSetupTests
- **RSD-015** The key check (PRV-021) MUST be `GET /domains?limit=1`: for the API key, 200 or 401 `restricted_api_key` (a sending-only key) means it works, and 400 or 401 with another error means it is refused (field `ApiKey`); for the domain setup key, only 200 means it works, and 401 `restricted_api_key` MUST be refused saying it needs Full access (field `DomainKey`). — tests: ProviderKeyCheckTests
- **RSD-016** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (arrays of addresses, `cc` and `bcc` only when not empty), and every file in `attachments` as `{"content": <base64>, "filename", "content_type"}`. — tests: ResendProviderTests

## Behaviour and edge cases

- The adapter name is `resend`. It is added on the admin interface's Providers page.
- Resend's free plan allows 100 emails per day (resets at midnight UTC) and 3,000 per month, with 3 domains
  (https://resend.com/docs/knowledge-base/resend-sending-limits). Daily windows therefore match our UTC windows.
- Resend limits requests to 10 per second per team. A per-second rate-limit answer is retried, not treated as a used-up quota.
- A 401 or 403 is treated as temporary on purpose: a wrong key or an unverified sender domain is fixable by the owner.
- Only the verified sending domain may be used in `from`; Resend answers 403 otherwise.

## Security and privacy notes

Credentials are sent only in the request headers to the provider's HTTPS endpoint. They come from configuration
(environment variable or user-secrets), never from the repository, and are never logged or stored in a message error.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API key, the free limit and window (suggested: 100 a day, 3,000 a month; check Resend's live pricing page), and, where Resend has webhooks, the webhook secret. The From address set on that page must be verified in Resend. Keys are stored encrypted in the database.

## Verification

Unit tests drive the adapter through a fake HTTP handler. No test calls the provider. A real send is a manual check once
the owner has an account, a verified sender and credentials. Startup behaviour is tested through the real host.

## Known limitations

- Not confirmed from Resend's pages: the exact name of the reply-to field (`reply_to` is used), the success status code
  (any 2xx is accepted) and the error body shape (`name` and `message` are read when present).
- Resend's `Idempotency-Key` header exists but is not used (a message id is not passed to adapters yet).
- Resend counts every To, CC and BCC recipient toward its quota, and so does mailgate (provider-rotation.md ROT-017).

## Change log

- 2026-12-19: New RSD-016: To, CC, BCC and files (Resend allows 50 `to` addresses and 40 MB after base64, and blocks executable types; none of mailgate's allowed extensions is blocked).
- 2026-12-13: RSD-015: key check on save (PRV-021).
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): RSD-010, RSD-011 no longer mention it; the adapter sends from the message's From address (PRV-018).
- 2026-12-13: Domain setup from the Domains page (domains.md): RSD-013, RSD-014.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-04: Added RSD-012 (provider message id).
- 2026-12-04: Initial spec and implementation (RSD-001 to RSD-011).
