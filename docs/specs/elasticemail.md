# Spec: Elastic Email provider adapter

Status: Implemented
ID prefix: ELE
Owner area: src/Mailgate.Infrastructure/Providers/ElasticEmail; src/Mailgate.Api (registration)

## Purpose

Sends one queued message through Elastic Email's v4 transactional API (`POST https://api.elasticemail.com/v4/emails/transactional`)
and translates Elastic Email's answer into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **ELE-001** The adapter MUST POST to `https://api.elasticemail.com/v4/emails/transactional` with the header `X-ElasticEmail-ApiKey: <key>` and a JSON body with `Recipients.To` (the single recipient) and `Content` holding `From` (the site's display name and the configured sender address), `Subject`, `ReplyTo` only when set, and `Body` with one `HTML` part and one `PlainText` part (each only when present, with `Charset` `utf-8`). — tests: ElasticEmailProviderTests
- **ELE-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &` before being put in `From`; when nothing is left the bare address MUST be used. — tests: ElasticEmailProviderTests
- **ELE-003** Any 2xx answer MUST be reported as sent. — tests: ElasticEmailProviderTests
- **ELE-004** HTTP 412 (an account or plan limit) MUST be reported as quota exhausted. — tests: ElasticEmailProviderTests
- **ELE-005** HTTP 400 whose `Error` starts with `APIKey` or `Access Denied` (missing, wrong, deleted or under-privileged key, disabled account), and HTTP 401 and 403, MUST be reported as a temporary failure saying the key or account needs attention. — tests: ElasticEmailProviderTests
- **ELE-006** HTTP 429 MUST be reported as a temporary failure, not as quota exhausted. — tests: ElasticEmailProviderTests
- **ELE-007** Other 4xx answers (except 408, 409, 412 and 429) MUST be reported as a permanent failure naming the HTTP status and Elastic Email's `Error`. — tests: ElasticEmailProviderTests
- **ELE-008** HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: ElasticEmailProviderTests
- **ELE-009** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key. — tests: ElasticEmailProviderTests
- **ELE-010** The adapter MUST refuse to be built without an API key or with an invalid sender address, naming the missing setting. — tests: ElasticEmailProviderTests
- **ELE-011** On success the adapter MUST return the response `MessageID` as the provider message id. — tests: ElasticEmailProviderTests
- **ELE-012** Adding `elasticemail` on the Providers page MUST be refused while its API key or the From address is missing, naming the field, and MUST succeed when all are present (provider-setup.md). — tests: ProviderAdaptersTests, ProviderAdminTests

## Behaviour and edge cases

- The adapter name is `elasticemail`. It is added on the admin interface's Providers page.
- Elastic Email's free Email API plan allows 3,000 emails per month and 100 per day, with the HTTP API included
  (https://elasticemail.com/email-api-pricing). Configure `Limit` 100 and `Window` `Daily`.
- The API key needs the `SendHttp` access level. Every From address must be on a domain verified in Elastic Email.
- Elastic Email's API has no 401 or 403: a bad key or missing permission comes back as 400 with a known `Error` text, which is
  treated as temporary on purpose because the owner can fix it.
- Elastic Email says its API does not return 429 today; it is still handled as a retry in case that changes.

## Security and privacy notes

The API key is sent only in a request header to Elastic Email's HTTPS endpoint. It is stored encrypted in the database (provider-setup.md), never in the repository, and is never logged or stored in a message error.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API key (SendHttp access level), the free limit and window (suggested: 100 a day, 3,000 a month; check Elastic Email's live pricing page), and, where Elastic Email has webhooks, the webhook secret. The From address set on that page must be verified in Elastic Email. Keys are stored encrypted in the database.

## Verification

Unit tests drive the adapter through a fake HTTP handler. No test calls the provider. A real send is a manual check once
the owner has an account, a verified domain and an API key. Startup behaviour is tested through the real host.

## Known limitations

- Domains are set up in the provider's dashboard, not on the Domains page (domains.md): its API documentation does not describe the whole domain setup.
- No webhook receiver: Elastic Email's pricing page lists webhook notifications as not included on the Free plan (Pro only), so
  bounces, complaints and unsubscribes from Elastic Email are not tracked and startup warns about it. A receiver (Elastic Email
  signs webhooks with HMAC-SHA256 in `X-ElasticEmail-Signature`) can be added if the account is upgraded.
- Not confirmed from Elastic Email's pages: the exact `Error` text for a sender on an unverified domain (it is a 400, so it
  fails the message permanently with that text) and the answer for a used-up daily allowance (412 is the only documented limit
  status; the local count is the main guard).
- Elastic Email's `Idempotency-Key` header exists but is not used.

## Change log

- 2026-12-13: Noted that domains are set up in the dashboard (domains.md); no requirement changed.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-12: Initial spec and implementation (ELE-001 to ELE-012).
