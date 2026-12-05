# Spec: Brevo provider adapter

Status: Implemented
ID prefix: BRV
Owner area: src/Mailgate.Infrastructure/Providers/Brevo; src/Mailgate.Api (registration)

## Purpose

Sends one queued message through Brevo's transactional email REST API
(`POST https://api.brevo.com/v3/smtp/email`) and translates Brevo's answer into the outcomes the dispatcher
understands (see queue.md): sent, quota exhausted, temporary failure, permanent failure.

## Requirements

- **BRV-001** The adapter MUST POST to `/v3/smtp/email` with the API key in the `api-key` header and a JSON body containing the sender (the configured sender address with the site's display name, at most 70 characters), the single recipient, the subject, the bodies, and the Reply-To only when one is set. — tests: BrevoProviderTests
- **BRV-002** A message with only a text body MUST also be sent with an HTML body made from the escaped text, because Brevo documents `htmlContent` as required without a template. — tests: BrevoProviderTests
- **BRV-003** HTTP 201 and 202 MUST be reported as sent. — tests: BrevoProviderTests
- **BRV-004** HTTP 429, and HTTP 400 with the code `not_enough_credits` or `Insufficient credits`, MUST be reported as quota exhausted. — tests: BrevoProviderTests
- **BRV-005** Any other HTTP 400 and any other 4xx (except 401, 403, 408 and 429) MUST be reported as a permanent failure that names Brevo's error code. — tests: BrevoProviderTests
- **BRV-006** HTTP 401, 403 and 400 with the codes `unauthorized`, `api-key not found`, `Authentication failed`, `permission_denied` or `account_under_validation` MUST be reported as a temporary failure saying the key or account needs attention, so messages wait instead of being lost. — tests: BrevoProviderTests
- **BRV-007** HTTP 408, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: BrevoProviderTests
- **BRV-008** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key. — tests: BrevoProviderTests
- **BRV-009** The adapter MUST refuse to be built without an API key or with an invalid sender address, naming the missing setting. — tests: BrevoProviderTests
- **BRV-010** When `brevo` is in the rotation list, the application MUST register the Brevo adapter and refuse to start if the API key or sender address is missing, naming the setting. — tests: ApiStartupTests
- **BRV-011** When `brevo` is in the rotation list and both settings are present, the application MUST start. — tests: ApiStartupTests
- **BRV-012** On success the adapter MUST return Brevo's `messageId` (or the first of `messageIds`) as the provider message id. — tests: BrevoProviderTests

## Behaviour and edge cases

- The adapter name is `brevo`. Use that name in `Mailgate:Rotation:Providers`.
- Brevo documents only the 400 error body (`code`, `message`) for this endpoint. Other statuses are classified by number.
- A 401 or 403 is treated as temporary on purpose: a wrong or expired key is the owner's mistake and fixable, so the
  message is retried with backoff rather than failed. Once the retry limit is reached it fails.
- A 429 is treated as quota exhausted, so rotation moves to the next provider until the provider's window resets.
  At this service's volume a real per-second rate limit is not expected.
- The error text Brevo returns is shortened to 200 characters, and the recipient, Reply-To, subject and API key are
  removed from it before it is stored.
- Brevo's response contains a `messageId`, saved as the provider message id (see delivery.md).

## Security and privacy notes

The API key is sent only in the `api-key` header to `api.brevo.com` over HTTPS and is never logged or stored in a
message error. It comes from configuration (environment variable or user-secrets), never from the repository.

## Configuration

- `Mailgate:Brevo:ApiKey`: Brevo API key (secret; use `Mailgate__Brevo__ApiKey` or user-secrets).
- `Mailgate:Sender:Address`: the From address on the shared sending domain, authenticated in Brevo (SPF, DKIM, DMARC).
- `Mailgate:Rotation:Providers`: an entry named `brevo` with its free limit and window (Brevo states 300 emails a day
  on its free plan: https://www.brevo.com/free-smtp-server/; check the live pricing page before relying on it).

## Verification

Unit tests drive the adapter through a fake HTTP handler. No test calls Brevo. A real send is a manual check once the
owner has a Brevo account, a verified sender and an API key.

## Known limitations

- Unverified against the live API: whether a recipient must already be a Brevo contact, and exactly what Brevo returns
  when the daily free limit is reached. The mapping above follows Brevo's documented error codes; the owner should
  confirm the daily-limit response with a real account and tell us what status and code appear.
- Retried sends after a worker crash can deliver twice (see queue.md); Brevo's idempotency header is not used because
  its behaviour is not documented beyond an example.
- No templates, attachments, CC or BCC.

## Change log

- 2026-12-04: Added BRV-012 (provider message id).
- 2026-12-04: Initial draft (BRV-001 to BRV-011).
