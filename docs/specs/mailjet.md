# Spec: Mailjet provider adapter

Status: Implemented
ID prefix: MLJ
Owner area: src/Mailgate.Infrastructure/Providers/Mailjet; src/Mailgate.Api (registration)

## Purpose

Sends one queued message through Mailjet's Send API v3.1 and translates its answer into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **MLJ-001** The adapter MUST POST to `https://api.mailjet.com/v3.1/send` with HTTP Basic authentication (API key as user name, secret key as password) and a body `{"Messages":[…]}` holding one message with `From` (the configured sender address and the site's display name), `To`, `Subject`, `TextPart` and `HTMLPart` (each only when present) and `ReplyTo` only when set. — tests: MailjetProviderTests
- **MLJ-002** A 2xx answer MUST be reported as sent unless the first message's `Status` is `error`, in which case it MUST be classified by that message's error status and code. — tests: MailjetProviderTests
- **MLJ-003** HTTP 429 MUST be reported as quota exhausted. — tests: MailjetProviderTests
- **MLJ-004** HTTP 401 and 403, and the error codes `mj-0001`, `mj-0015`, `send-0006`, `send-0007` and `send-0008`, MUST be reported as a temporary failure saying the key, account or sender needs attention. — tests: MailjetProviderTests
- **MLJ-005** Other 4xx answers (except 408 and 429) MUST be reported as a permanent failure naming Mailjet's error code. — tests: MailjetProviderTests
- **MLJ-006** HTTP 408, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: MailjetProviderTests
- **MLJ-007** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body, the API key or the secret key. — tests: MailjetProviderTests
- **MLJ-008** The adapter MUST refuse to be built without an API key or a secret key, naming the missing setting. — tests: MailjetProviderTests
- **MLJ-009** Adding `mailjet` on the Providers page MUST be refused while its API key or secret key is missing, naming the field, and MUST succeed when all are present (provider-setup.md). — tests: ProviderAdaptersTests, ProviderAdminTests
- **MLJ-010** On success the adapter MUST return the first recipient's `MessageID` from the response as the provider message id. — tests: MailjetProviderTests
- **MLJ-011** Domain setup (domains.md) MUST use the API key and secret key (Basic authentication) against `https://api.mailjet.com/v3/REST/`: a domain is the sender `*@<domain>`, read with `GET sender?Email=*@<domain>` (none, or only deleted ones, means not added), added with `POST sender` `{"Email":"*@<domain>","EmailType":"transactional"}`, and its records read from the `GET dns` entry whose `Domain` is the domain: the DKIM TXT (`DKIMRecordName`, `DKIMRecordValue`), the SPF terms (`SPFRecordValue`) and the ownership TXT (`OwnerShipTokenRecordName`, `OwnerShipToken`). Checking MUST call `POST dns/{id}/check` and `POST sender/{id}/validate`, then read again. The domain is verified when the sender is `Active` and `DKIMStatus` is `OK`. — tests: MailjetDomainSetupTests
- **MLJ-012** In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with Mailjet's `ErrorMessage`, never containing a key; cancellation by the caller MUST propagate. — tests: MailjetDomainSetupTests
- **MLJ-013** The key check (PRV-021) MUST be `GET https://api.mailjet.com/v3/REST/sender?Limit=1` with Basic authentication: 200 means the keys work; 401 means the API key and secret key pair is refused (field `ApiKey`). — tests: ProviderKeyCheckTests
- **MLJ-014** Every To address MUST go in `To`, CC addresses in `Cc` and BCC addresses in `Bcc` (each `[{"Email": …}]`, each only when not empty), and every file in `Attachments` as `{"ContentType", "Filename", "Base64Content"}`. — tests: MailjetProviderTests
- **MLJ-015** Mailjet answers a `MessageID` per recipient (under `Messages[0].To`, `Cc` and `Bcc`); each MUST be returned with its address (letter case ignored) so it is saved with that recipient (delivery.md DLV-009), and the first To recipient's id stays the message's id. — tests: MailjetProviderTests

## Behaviour and edge cases

- The adapter name is `mailjet`. It is added on the admin interface's Providers page.
- Mailjet's free plan allows 200 emails per day and 6,000 per month (https://www.mailjet.com/pricing/).
- Mailjet reports each message's result inside the response (`Messages[].Status`, `Errors[]`), so a 2xx status alone is not success.
- The From address must be a validated sender in Mailjet (error codes `send-0007` and `send-0008`); until then messages wait and retry.
- A 401/403 is temporary on purpose: the owner can fix the key or validate the sender.

## Security and privacy notes

Credentials are sent only in the request headers to the provider's HTTPS endpoint. They come from configuration
(environment variable or user-secrets), never from the repository, and are never logged or stored in a message error.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API key and secret key, the free limit and window (suggested: 200 a day, 6,000 a month; check Mailjet's live pricing page), and, where Mailjet has webhooks, the webhook secret. The From address set on that page must be verified in Mailjet. Keys are stored encrypted in the database.

## Verification

Unit tests drive the adapter through a fake HTTP handler. No test calls the provider. A real send is a manual check once
the owner has an account, a verified sender and credentials. Startup behaviour is tested through the real host.

## Known limitations

- Not found in Mailjet's documentation: what is returned when the daily or monthly limit is reached. Only HTTP 429 is
  treated as a used-up quota. If Mailjet answers a used-up quota another way, the owner should tell us the status and
  error code seen, and the mapping will be extended.
- The documented success status is unclear (the guide shows a body, the OpenAPI page lists 201); any 2xx is accepted.
- Whether domain authentication is required on the free plan is not stated in the pages read.

## Change log

- 2026-12-19: New MLJ-014 and MLJ-015: To, CC, BCC and files, and the id Mailjet gives each recipient (v3.1 Send API, read 2026-12-18; the whole request may be 15 MB, the smallest limit of the five).
- 2026-12-13: MLJ-013: key check on save (PRV-021).
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): MLJ-008, MLJ-009 no longer mention it; the adapter sends from the message's From address (PRV-018).
- 2026-12-13: Domain setup from the Domains page (domains.md): MLJ-011, MLJ-012.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-04: Added MLJ-010 (provider message id).
- 2026-12-04: Initial spec and implementation (MLJ-001 to MLJ-009).
