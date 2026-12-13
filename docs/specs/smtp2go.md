# Spec: SMTP2GO provider adapter

Status: Deprecated
ID prefix: SGO
Owner area: none (removed 2026-12-13)

## Purpose

**Removed on 2026-12-13, at the owner's request** (the owner found the platform unreliable to work with). The adapter, its webhook receiver, its domain setup and their tests were deleted; this spec is kept so its requirement IDs are never reused. Everything below describes the removed adapter.

Sends one queued message through SMTP2GO's email API (`POST https://api.smtp2go.com/v3/email/send`) and translates
SMTP2GO's answer into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **SGO-001** ~~The adapter MUST POST to `https://api.smtp2go.com/v3/email/send` with the header `X-Smtp2go-Api-Key: <key>` and a JSON body with `sender` (the site's display name and the configured sender address), `to` (the single recipient), `subject`, `html_body` and `text_body` (each only when present) and, only when a Reply-To is set, `custom_headers` holding one `{"header":"Reply-To","value":<address>}` entry.~~ (removed 2026-12-13) — tests: manual
- **SGO-002** ~~A display name MUST be reduced to letters, digits, spaces and `. - _ ' &` before being put in `sender`; when nothing is left the bare address MUST be used.~~ (removed 2026-12-13) — tests: manual
- **SGO-003** ~~A 2xx answer MUST be reported as sent only when `data.failed` is absent or 0 and `data.failures` is absent or empty.~~ (removed 2026-12-13) — tests: manual
- **SGO-004** ~~A 2xx answer with `data.failed` above 0 or a non-empty `data.failures` MUST be reported as a temporary failure (SMTP2GO answers 200 even when a send fails).~~ (removed 2026-12-13) — tests: manual
- **SGO-005** ~~HTTP 402 ("the parameters were valid but the request failed") MUST be reported as quota exhausted, so mail moves to the next provider.~~ (removed 2026-12-13) — tests: manual
- **SGO-006** ~~HTTP 429 MUST be reported as a temporary failure, not as quota exhausted.~~ (removed 2026-12-13) — tests: manual
- **SGO-007** ~~HTTP 401 and 403 MUST be reported as a temporary failure saying the key or account needs attention.~~ (removed 2026-12-13) — tests: manual
- **SGO-008** ~~Other 4xx answers (except 408, 409, 402 and 429) MUST be reported as a permanent failure naming SMTP2GO's `error_code`, read from `data` or from the top level of the body.~~ (removed 2026-12-13) — tests: manual
- **SGO-009** ~~HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **SGO-010** ~~Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key.~~ (removed 2026-12-13) — tests: manual
- **SGO-011** ~~The adapter MUST refuse to be built without an API key or with an invalid sender address, naming the missing setting.~~ (removed 2026-12-13) — tests: manual
- **SGO-012** ~~On success the adapter MUST return `data.email_id` as the provider message id.~~ (removed 2026-12-13) — tests: manual
- **SGO-013** ~~Adding `smtp2go` on the Providers page MUST be refused while its API key or the From address is missing, naming the field, and MUST succeed when all are present (provider-setup.md).~~ (removed 2026-12-13) — tests: manual
- **SGO-014** ~~Domain setup (domains.md) MUST use the API key, which must be allowed the `/domain/*` endpoints: a domain MUST be read with `POST /domain/view` `{"domain"}` (no entry with that `fulldomain` means not added), added with `POST /domain/add` `{"domain","auto_verify":true}` and checked with `POST /domain/verify` `{"domain"}`. The records MUST be two CNAMEs: `<dkim_selector>._domainkey.<domain>` to `dkim_value` and `<rpath_selector>.<domain>` to `rpath_value`; the domain is verified when `dkim_verified` and `rpath_verified` are true.~~ (removed 2026-12-13) — tests: manual
- **SGO-015** ~~In domain setup, HTTP 401 or 403 or the error code `ENDPOINT_PERMISSION_DENIED` MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with SMTP2GO's `error`, never containing the key; cancellation by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual

## Behaviour and edge cases

- The adapter name is `smtp2go`. It is added on the admin interface's Providers page.
- SMTP2GO's free plan allows 1,000 emails per month (https://www.smtp2go.com/pricing/). Other sites report a 200-per-day cap
  as well; SMTP2GO's own pricing page does not state one. Configure `Limit` 1000 and `Window` `Monthly`.
- `fastaccept` is not set: with it SMTP2GO leaves out `succeeded`, `failed` and `failures`, and SGO-003 needs them.
- A failure inside a 200 answer is treated as temporary on purpose: the documentation does not say what such a failure means,
  and retrying cannot lose mail, while a permanent failure would.
- SMTP2GO documents no answer for a used-up quota. HTTP 402 is the only status that fits, so it moves mail to the next provider
  until the window resets. The local count (`Limit`) is the main guard.
- An address that sends too many requests or errors gets 429 for at least one minute; that is a retry, not a used-up quota.
- A 401 or 403 is treated as temporary on purpose: a wrong key or a key without permission is fixable by the owner.

## Security and privacy notes

The API key is sent only in a request header to SMTP2GO's HTTPS endpoint (not in the JSON body, which SMTP2GO also accepts).
It is stored encrypted in the database (provider-setup.md), never in the repository, and is never logged or stored
in a message error.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API key, the free limit and window (suggested: 1,000 a month; check SMTP2GO's live pricing page), and, where SMTP2GO has webhooks, the webhook secret. The From address set on that page must be verified in SMTP2GO. Keys are stored encrypted in the database.

## Verification

Nothing to verify: the adapter was removed on 2026-12-13. `ProviderAdaptersTests` checks that it is no longer offered (PRV-019).

## Known limitations

- Not confirmed from SMTP2GO's pages: which status or error code a used-up monthly quota gets (SGO-005 assumes 402), and
  what a failure inside a 200 answer looks like beyond the `failed` count and `failures` list.
- The regional endpoints (`us-api`, `eu-api`, `au-api`) are not used; the global endpoint is.
- SMTP2GO counts every To, CC and BCC recipient toward its quota; mailgate sends one recipient per message.

## Change log

- 2026-12-13: Removed at the owner's request (provider-setup.md PRV-019). Every SGO requirement is struck through.
- 2026-12-13: Domain setup from the Domains page (domains.md): SGO-014, SGO-015.
- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-12: Initial spec and implementation (SGO-001 to SGO-013).
