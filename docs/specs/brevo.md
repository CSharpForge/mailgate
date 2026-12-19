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
- **BRV-009** The adapter MUST refuse to be built without an API key, naming the missing setting. — tests: BrevoProviderTests
- **BRV-010** Adding `brevo` on the Providers page MUST be refused while its API key is missing, naming the field (provider-setup.md). — tests: ProviderAdaptersTests, ProviderAdminTests
- **BRV-011** Adding `brevo` on the Providers page with its API key MUST succeed, and the provider MUST be used from the next send (provider-setup.md). — tests: ProviderAdaptersTests, ProviderAdminTests
- **BRV-012** On success the adapter MUST return Brevo's `messageId` (or the first of `messageIds`) as the provider message id. — tests: BrevoProviderTests
- **BRV-013** Domain setup (domains.md) MUST use the API key: it MUST read a domain with `GET /v3/senders/domains/{domain}` (404 means not added), add it with `POST /v3/senders/domains` `{"name"}` (an answer that it already exists MUST read it instead), and check it with `PUT /v3/senders/domains/{domain}/authenticate` followed by a read. The records MUST be every entry of `dns_records` that has a type and a value (type, `host_name` relative to the domain, value; an empty host is the domain itself), not only the documented `brevo_code`, `dkim_record` and `dmarc_record`: the live API asks for DKIM as two CNAMEs (`brevo1._domainkey`, `brevo2._domainkey`) under keys its reference does not list. The purpose is DKIM or DMARC when the key names it, Ownership for the Brevo code; the domain is verified when `authenticated` is true. — tests: BrevoDomainSetupTests
- **BRV-014** In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with Brevo's `message`, never containing the key; cancellation by the caller MUST propagate. — tests: BrevoDomainSetupTests
- **BRV-015** The key check (provider-setup.md PRV-021) MUST be `GET /v3/account` with the API key: 200 means it works; 401, or 400 whose `code` is `unauthorized`, means it is refused (field `ApiKey`). — tests: ProviderKeyCheckTests
- **BRV-016** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (each `[{"email": …}]`, each list only when not empty), and every file in `attachment` as `{"content": <base64>, "name": <file name>}` (Brevo takes no content type; it goes by the name, so mailgate allows only Brevo's extensions, send-api.md API-018). — tests: BrevoProviderTests

## Behaviour and edge cases

- The adapter name is `brevo`. It is added on the admin interface's Providers page.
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
message error. It is stored encrypted in the database (provider-setup.md), never in the repository.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API key, the free limit and window (suggested: 300 a day (https://www.brevo.com/free-smtp-server/); check Brevo's live pricing page), and, where Brevo has webhooks, the webhook secret. The From address set on that page must be verified in Brevo. Keys are stored encrypted in the database.

## Verification

Unit tests drive the adapter through a fake HTTP handler. No test calls Brevo. A real send is a manual check once the
owner has a Brevo account, a verified sender and an API key.

## Known limitations

- Unverified against the live API: whether a recipient must already be a Brevo contact, and exactly what Brevo returns
  when the daily free limit is reached. The mapping above follows Brevo's documented error codes; the owner should
  confirm the daily-limit response with a real account and tell us what status and code appear.
- Retried sends after a worker crash can deliver twice (see queue.md); Brevo's idempotency header is not used because
  its behaviour is not documented beyond an example.
- No Brevo templates (mailgate's own templates are filled in before sending, templates.md). Brevo answers one `messageId` for the
  whole message, so all its recipients share it; reports name the address (delivery.md DLV-009).

## Change log

- 2026-12-19: New BRV-016: To, CC, BCC and files (Brevo's `cc`, `bcc` and `attachment` fields, read in its API reference on 2026-12-18).
- 2026-12-13: BRV-013 reads every `dns_records` entry: adding a real domain showed Brevo wants two DKIM CNAMEs that the documented `dkim_record` does not carry, so Brevo could never have authenticated the domain.
- 2026-12-13: BRV-015: key check on save (PRV-021).
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): BRV-009, BRV-010, BRV-011 no longer mention it; the adapter sends from the message's From address (PRV-018).
- 2026-12-13: Domain setup from the Domains page (domains.md): BRV-013, BRV-014.
- 2026-12-12: BRV-010 and BRV-011 had become identical; BRV-010 is now the refusal, BRV-011 the success.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-04: Added BRV-012 (provider message id).
- 2026-12-04: Initial draft (BRV-001 to BRV-011).
