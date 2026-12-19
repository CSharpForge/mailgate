# Spec: Maileroo provider adapter

Status: Implemented
ID prefix: MLR
Owner area: src/Mailgate.Infrastructure/Providers/Maileroo; src/Mailgate.Infrastructure/Providers/ProviderAdapters.cs (registration)

## Purpose

Sends one queued message through Maileroo's Email API v2 and translates its answer into the outcomes the dispatcher understands (see queue.md). Maileroo's free plan sends 3,000 emails a month for 2 domains; its webhooks are signed (webhooks.md HOK-110 to HOK-112).

## Requirements

- **MLR-001** The adapter MUST POST to `https://smtp.maileroo.com/api/v2/emails` with the header `X-Api-Key: <sending key>` and a JSON body with `from` (`address` the sender address, `display_name` the site's display name), `to` (the single recipient as `{"address": …}`), `subject`, `html` and `plain` (each only when not empty), `reply_to` (`{"address": …}`) only when set, and `tracking` false. — tests: MailerooProviderTests
- **MLR-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left `display_name` MUST be left out. — tests: MailerooProviderTests
- **MLR-003** A 2xx answer MUST be reported as sent with `data.reference_id` as the provider message id, unless its body says `success` false, which MUST be a temporary failure. — tests: MailerooProviderTests
- **MLR-004** HTTP 402, and any 4xx answer whose `message` names a quota, a credit, or a sending limit that is reached or exceeded, MUST be reported as quota exhausted. — tests: MailerooProviderTests
- **MLR-005** Any other HTTP 429 MUST be reported as a temporary failure. — tests: MailerooProviderTests
- **MLR-006** HTTP 401 and 403 MUST be reported as a temporary failure saying the key or account needs attention. — tests: MailerooProviderTests
- **MLR-007** Other 4xx answers (413 included) MUST be reported as a permanent failure naming the status and Maileroo's `message`. — tests: MailerooProviderTests
- **MLR-008** HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: MailerooProviderTests
- **MLR-009** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the sending key. — tests: MailerooProviderTests
- **MLR-010** The adapter MUST refuse to be built without a sending key, naming the setting. — tests: MailerooProviderTests
- **MLR-011** Adding `maileroo` on the Providers page MUST be refused while its sending key is missing, and its suggested limit MUST be 3,000 a month. — tests: ProviderAdaptersTests, ProviderAdminTests
- **MLR-012** Domain setup (domains.md) MUST use the optional account API key (`roo_…` with the `domains.read`, `domains.write` and `domains.dns_records.write` scopes, provider-setup.md PRV-020) against `https://api.maileroo.com/v1/`; without it the provider shows "No domain setup key". A domain MUST be found in `GET domains?page=N` by `domain_name` (at most 10 pages), read with `GET domains/{id}`, added with `POST domains` `{"type":"custom","domain_name"}` and checked with `POST domains/{id}/scan-dns` followed by a read. The records MUST be the TXT records `dkim_record`, `spf_record` and `dmarc_record` (`host`, `record`); `mx_record` and `tracking_record` MUST NOT be asked for. The domain is verified when `status` is true. — tests: MailerooDomainSetupTests, ProviderAdaptersTests
- **MLR-013** In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with Maileroo's `error.message`, never containing a key; cancellation by the caller MUST propagate. — tests: MailerooDomainSetupTests
- **MLR-014** Maileroo documents no read-only request for a sending key, so only the domain setup key MUST be checked (PRV-021), with `GET https://api.maileroo.com/v1/domains?page=1`: 200 means it works; 401 means it is refused; 403 means it lacks the domains scopes (field `DomainKey`). — tests: ProviderKeyCheckTests
- **MLR-015** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (each `[{"address": …}]`, each only when not empty), and every file in `attachments` as `{"file_name", "content": <base64>, "content_type"}`. — tests: MailerooProviderTests

## Behaviour and edge cases

- The adapter name is `maileroo`. It is added on the admin interface's Providers page.
- Free plan: 3,000 emails a month, 2 sending domains, API and SMTP (https://maileroo.com/pricing). No daily limit is stated.
- The From address must be on a domain verified in Maileroo; the sending key is made under Domains, Sending Keys.
- Open and click tracking are switched off (`tracking` false): mailgate ignores them.

## Security and privacy notes

The credential is sent only in a request header to Maileroo's HTTPS endpoint. It is stored encrypted (provider-setup.md) and is never
logged or stored in a message error. Error texts are cleaned of the recipient, Reply-To, subject, bodies and credential, and shortened.

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner enters the sending key, the limit and window (suggested: 3,000 a month),
the sending domains if wanted (PRV-017), and the webhook secret (webhooks.md).

## Verification

Unit tests drive the adapter through a fake HTTP handler; no test calls Maileroo. A real send is a manual check once the owner has an
account, verified domains and a key.

## Known limitations

- Whether webhooks are included on the free plan is not stated on the pricing page (the feature list names them without a plan).
- What Maileroo answers when the monthly allowance is used up is not documented; MLR-004 is a best guess.
- Whether the webhooks' `message_reference_id` equals the `reference_id` returned when sending is not stated; if not, delivery states may not attach (suppression still works by address).

## Change log

- 2026-12-19: New MLR-015: To, CC, BCC and files (Maileroo allows 500 recipients, 32 files and 26,214,400 bytes of files, read 2026-12-18).
- 2026-12-13: MLR-014: key check on save (PRV-021); the sending key cannot be checked.
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): MLR-010, MLR-011 no longer mention it; the adapter sends from the message's From address (PRV-018).
- 2026-12-13: Domain setup from the Domains page (domains.md): MLR-012, MLR-013.
- 2026-12-13: Initial spec and implementation (MLR-001 to MLR-011), at the owner's request (free plan with more than one sending domain, provider-setup.md PRV-019).
