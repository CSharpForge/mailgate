# Spec: MailerSend provider adapter

Status: Implemented
ID prefix: MSD
Owner area: src/Mailgate.Infrastructure/Providers/MailerSend; src/Mailgate.Api (registration)

## Purpose

Sends one queued message through MailerSend's email API (`POST https://api.mailersend.com/v1/email`) and translates
MailerSend's answer into the outcomes the dispatcher understands (see queue.md).

## Requirements

- **MSD-001** The adapter MUST POST to `https://api.mailersend.com/v1/email` with `Authorization: Bearer <token>` and a JSON body with `from` (`email` the configured sender address, `name` the site's display name), `to` (one entry with the recipient's `email`), `subject`, `html` and `text` (each only when present) and `reply_to` (`email`) only when set. — tests: MailerSendProviderTests
- **MSD-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &` before being put in `from.name`; when nothing is left `from.name` MUST be left out. — tests: MailerSendProviderTests
- **MSD-003** A 2xx answer MUST be reported as sent, with the `x-message-id` header as the provider message id. — tests: MailerSendProviderTests
- **MSD-004** A 2xx answer without `x-message-id` whose warnings include `ALL_SUPPRESSED` MUST be reported as a permanent failure (MailerSend did not send it). — tests: MailerSendProviderTests
- **MSD-005** HTTP 429 MUST be reported as quota exhausted when the message holds `#MS42901` (daily API quota) or the header `x-apiquota-remaining` is 0, and as a temporary failure otherwise (per-minute rate limit). — tests: MailerSendProviderTests
- **MSD-006** HTTP 422 holding `#MS42242` (monthly overage limit), `#MS42204` (email usage limit) or `#MS42222` (trial domain quota) MUST be reported as quota exhausted. — tests: MailerSendProviderTests
- **MSD-007** HTTP 401, 403 and a 422 holding `#MS42207` (unverified sending domain) MUST be reported as a temporary failure saying the key or account needs attention. — tests: MailerSendProviderTests
- **MSD-008** Other 4xx answers (except 408, 409, 421 and 429) MUST be reported as a permanent failure naming the HTTP status and MailerSend's error texts. — tests: MailerSendProviderTests
- **MSD-009** HTTP 408, 409, 421 (maintenance), any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: MailerSendProviderTests
- **MSD-010** Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API token. — tests: MailerSendProviderTests
- **MSD-011** The adapter MUST refuse to be built without an API token or with an invalid sender address, naming the missing setting. — tests: MailerSendProviderTests
- **MSD-012** Adding `mailersend` on the Providers page MUST be refused while its API token or the From address is missing, naming the field, and MUST succeed when all are present (provider-setup.md). — tests: ProviderAdaptersTests, ProviderAdminTests

## Behaviour and edge cases

- The adapter name is `mailersend`. It is added on the admin interface's Providers page.
- MailerSend's free plan allows 500 emails per month and 100 API requests per day, with 1 sending domain, 1 API token and
  1 webhook (https://www.mailersend.com/pricing). Configure `Limit` 16 and `Window` `Daily`: 16 a day stays under 500 in any
  month and far under 100 requests a day. With `Limit` 500 and `Monthly` instead, a busy day hits the 100-request daily quota,
  and that 429 (`#MS42901`) marks MailerSend as used up until the monthly window resets.
- The daily API quota resets at midnight UTC (https://developers.mailersend.com/general.html).
- Until MailerSend approves the account, a message may have only one recipient; mailgate always sends one.
- A 401, 403 or an unverified domain is treated as temporary on purpose: it is fixable by the owner.
- MailerSend keeps its own suppression list. When it drops the only recipient it answers 202 with `ALL_SUPPRESSED` and no
  message id; that message is not retried.

## Security and privacy notes

The API token is sent only in the Authorization header to MailerSend's HTTPS endpoint. It is stored encrypted in the database
(provider-setup.md), never in the repository, and is never logged or stored in a message error.

## Configuration

Nothing in configuration. On the admin interface's Providers page (provider-setup.md) the owner enters the API token, the free limit and window (suggested: 500 a month and 100 API requests a day, so 16 a day; check MailerSend's live pricing page), and, where MailerSend has webhooks, the webhook secret. The From address set on that page must be verified in MailerSend. Keys are stored encrypted in the database.

## Verification

Unit tests drive the adapter through a fake HTTP handler. No test calls the provider. A real send is a manual check once
the owner has an account, a verified domain and an API token. Startup behaviour is tested through the real host.

## Known limitations

- mailgate has one window per provider, so MailerSend's two limits (500 a month, resetting every 30 days from sign-up, and
  100 requests a day) are approximated by a daily limit. If the monthly allowance still runs out, a 422 with `#MS42242` or
  `#MS42204` marks MailerSend as used up until the next day, costing one attempt a day until it resets.
- MailerSend's pricing page asks for card details to prevent abuse; whether the free plan needs one is not stated.

## Change log

- 2026-12-12: Credentials, From address and quota are set up on the Providers page instead of configuration (provider-setup.md); the start-up requirement became a Providers-page requirement.
- 2026-12-12: Initial spec and implementation (MSD-001 to MSD-012).
