# Spec: AhaSend provider adapter

Status: Implemented
ID prefix: AHS
Owner area: src/Mailgate.Infrastructure/Providers/AhaSend; src/Mailgate.Infrastructure/Providers/ProviderAdapters.cs (registration)

## Purpose

Sends one queued message through AhaSend's API v2 and translates its answer into the outcomes the dispatcher understands (see queue.md). AhaSend's free plan sends 1,000 emails a month for up to 3 domains and includes signed webhooks, so bounces are tracked (webhooks.md HOK-100 to HOK-103).

## Requirements

- **AHS-001** The adapter MUST POST to `https://api.ahasend.com/v2/accounts/{account id}/messages/conversation` with `Authorization: Bearer <key>` and a JSON body with `from` (`email` the sender address, `name` the site's display name), `to` (the To addresses, each `{"email": …}`), `subject`, `html_content` and `text_content` (each only when not empty) and `reply_to` (`{"email": …}`) only when set. — tests: AhaSendProviderTests
- **AHS-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left `name` MUST be left out. — tests: AhaSendProviderTests
- **AHS-003** A 2xx answer MUST be reported as sent. — tests: AhaSendProviderTests
- **AHS-004** On success the provider message id MUST be the `id` of the first accepted entry of `data`; when every entry's `status` is `error` the message MUST instead be reported as a permanent failure with the first entry's cleaned `error` text. — tests: AhaSendProviderTests
- **AHS-005** HTTP 402, and any 4xx answer whose `message` names a quota, a credit, or a sending limit that is reached or exceeded, MUST be reported as quota exhausted. — tests: AhaSendProviderTests
- **AHS-006** Any other HTTP 429 (AhaSend's request rate limit) MUST be reported as a temporary failure. — tests: AhaSendProviderTests
- **AHS-007** HTTP 401, 403 and 404 (key, scope, account or IP allow list) MUST be reported as a temporary failure saying the key or account needs attention. — tests: AhaSendProviderTests
- **AHS-008** Other 4xx answers MUST be reported as a permanent failure naming the status and AhaSend's `message`. — tests: AhaSendProviderTests
- **AHS-009** HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: AhaSendProviderTests
- **AHS-010** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key. — tests: AhaSendProviderTests
- **AHS-011** The adapter MUST refuse to be built without an API key, with an account id that is not letters, digits and hyphens only (it is part of the path), naming the setting. — tests: AhaSendProviderTests
- **AHS-012** Adding `ahasend` on the Providers page MUST ask for the account ID and API key, MUST be refused while one of them is missing, and its suggested limit MUST be 1,000 a month. — tests: ProviderAdaptersTests, ProviderAdminTests
- **AHS-013** Domain setup (domains.md) MUST use the account ID and the optional domain setup key (a key with the scopes `domains:read` and `domains:write`, provider-setup.md PRV-020); without the key the provider shows "No domain setup key". A domain MUST be read with `GET /v2/accounts/{account}/domains/{domain}` (404 means not added), added with `POST /v2/accounts/{account}/domains` `{"domain"}` (409 MUST read it instead) and checked with `POST /v2/accounts/{account}/domains/{domain}/check-dns`. The records MUST be the `dns_records` entries marked `required` (type, `host`, `content`); the domain is verified when `dns_valid` is true. — tests: AhaSendDomainSetupTests, ProviderAdaptersTests
- **AHS-014** In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with AhaSend's `message`, never containing a key; cancellation by the caller MUST propagate. — tests: AhaSendDomainSetupTests
- **AHS-015** The key check (PRV-021) MUST be `GET /v2/ping` with the API key (it works with any scope) and, when the domain setup key is given, `GET /v2/accounts/{account}/domains?limit=1` with it: 200 means it works; 401 means the key is refused; 403 means it is refused as not allowed (missing scope or IP allow list) (fields `ApiKey`, `DomainKey`). — tests: ProviderKeyCheckTests
- **AHS-016** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (each `[{"email": …}]`, each only when not empty), and every file in `attachments` as `{"data": <base64>, "base64": true, "content_type", "file_name"}`. — tests: AhaSendProviderTests
- **AHS-017** AhaSend answers one `data` entry per recipient copy, each with its own `id` and `recipient.email`. Each accepted copy's id MUST be returned with its address (delivery.md DLV-009); the message MUST be reported as a permanent failure only when every copy has `status` `error`, otherwise it is sent. — tests: AhaSendProviderTests

## Behaviour and edge cases

- The adapter name is `ahasend`. It is added on the admin interface's Providers page.
- Free plan: 1,000 emails a month (transactional and campaigns together), 3 sending domains, webhooks, API and SMTP (https://ahasend.com/pricing, https://ahasend.com/docs/facts.md). Every delivery attempt counts, bounces included.
- The API key needs the `messages:send` scope for the sending domains (AhaSend: Credentials, API Key v2).
- AhaSend sends a separate copy per recipient, all with one `Message-ID` header; a copy AhaSend refused while others were accepted is
  not retried (its recipient keeps the message's id and no delivery state).
- A 401, 403 or 404 is temporary on purpose: a wrong key, scope or account id is fixable by the owner.

## Security and privacy notes

The credential is sent only in a request header to AhaSend's HTTPS endpoint. It is stored encrypted (provider-setup.md) and is never
logged or stored in a message error. Error texts are cleaned of the recipient, Reply-To, subject, bodies and credential, and shortened.

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner enters the account ID and the API key, the limit and window (suggested: 1,000 a month),
the sending domains if wanted (PRV-017), and the webhook secret (webhooks.md).

## Verification

Unit tests drive the adapter through a fake HTTP handler; no test calls AhaSend. A real send is a manual check once the owner has an
account, verified domains and a key.

## Known limitations

- What AhaSend answers when the monthly allowance is used up is not documented; AHS-005 is a best guess. Mailgate counts its own sends, so it normally switches provider first.
- Open and click tracking are left at the account's settings (the API page read does not name a per-message switch).
- The `Idempotency-Key` header is not used yet.

## Change log

- 2026-12-19: AHS-001 and AHS-004 now use the conversation endpoint (`/messages/conversation`, the one that takes CC and BCC; documented 2026-12-18: 202 answer, 50 recipients in all, `reply_to` allowed, no substitutions); new AHS-016 and AHS-017 for To, CC, BCC, files and the id AhaSend gives each copy.
- 2026-12-13: AHS-015: key check on save (PRV-021).
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): AHS-011 and AHS-012 no longer mention it.
- 2026-12-13: Domain setup from the Domains page (domains.md): AHS-013, AHS-014.
- 2026-12-13: Initial spec and implementation (AHS-001 to AHS-012), at the owner's request (free plan with more than one sending domain, provider-setup.md PRV-019).
