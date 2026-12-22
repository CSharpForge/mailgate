# Spec: SendPulse provider adapter

Status: Implemented
ID prefix: SPL
Owner area: src/Mailgate.Infrastructure/Providers/SendPulse; src/Mailgate.Infrastructure/Providers/ProviderAdapters.cs (registration)

## Purpose

Sends one queued message through SendPulse's transactional email (SMTP service) API and translates its answer into the outcomes the
dispatcher understands (see queue.md). SendPulse's free SMTP plan sends 12,000 emails a month, at most 50 an hour, for 2 sending
domains, with no card on file. Its delivery reports are read as described in webhooks.md (HOK-140 to HOK-142).

## Requirements

- **SPL-001** The adapter MUST POST to `https://api.sendpulse.com/smtp/emails` with `Authorization: Bearer <API key>` and a JSON body `{"email": {...}}` holding `from` (`email` the sender address, `name` the site's display name), `to` (the To addresses, each `{"email": …}`), `subject`, `html` (the HTML body's UTF-8 bytes in base64), `text` and `reply_to` (`{"email": …}`) only when set. — tests: SendPulseProviderTests
- **SPL-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left the sender address MUST be used as `name`, because SendPulse requires one. — tests: SendPulseProviderTests
- **SPL-003** SendPulse requires an HTML body. A message without one MUST get one made from its text (HTML-encoded, each line break a `<br>`), and the text MUST still be sent as `text`. A message without text MUST leave `text` out and set `auto_plain_text` to true, so SendPulse makes the text part. — tests: SendPulseProviderTests
- **SPL-004** A 2xx answer whose `result` is true MUST be reported as sent, with `id` as the provider message id. A 2xx answer without `result` true MUST be reported as a temporary failure. — tests: SendPulseProviderTests
- **SPL-005** A 4xx answer whose `message` says the sending quota or bandwidth is exceeded, that sending from the account is currently limited, or otherwise names a quota, a credit or a sending limit that is reached or exceeded, MUST be reported as quota exhausted. — tests: SendPulseProviderTests
- **SPL-006** Any other HTTP 429 (SendPulse's request rate limit) MUST be reported as a temporary failure. — tests: SendPulseProviderTests
- **SPL-007** HTTP 401 and 403 (key, IP restriction or expired account), and a 4xx answer whose `message` is "Sender is not valid" or says there is no such SMTP user, MUST be reported as a temporary failure saying the key, account or sender needs attention. — tests: SendPulseProviderTests
- **SPL-008** Other 4xx answers, "Message size limit exceeded" included (it is about the message, not the quota), MUST be reported as a permanent failure naming the status and SendPulse's `message`. — tests: SendPulseProviderTests
- **SPL-009** HTTP 408, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: SendPulseProviderTests
- **SPL-010** Failure details MUST NOT contain a recipient, the Reply-To address, the subject, a body, a file name or the API key. — tests: SendPulseProviderTests
- **SPL-011** The adapter MUST refuse to be built without an API key, naming the setting. — tests: SendPulseProviderTests
- **SPL-012** Adding `sendpulse` on the Providers page MUST ask for the API key, MUST be refused while it is missing, MUST offer a webhook secret, its suggested limit MUST be 50 an hour (provider-rotation.md ROT-020), and it MUST NOT offer domain setup. — tests: ProviderAdaptersTests, ProviderAdminTests
- **SPL-013** The key check (PRV-021) MUST be `GET /smtp/senders` with the API key: 2xx means it works; 401 and 403 mean the key is refused (field `ApiKey`). — tests: ProviderKeyCheckTests
- **SPL-014** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (each `[{"email": …}]`, each only when not empty), and every file in `attachments_binary` as file name to base64 content. A file name already used in the message MUST get ` (2)`, ` (3)` … before its extension, so no file is lost. — tests: SendPulseProviderTests

## Behaviour and edge cases

- The adapter name is `sendpulse`. It is added on the admin interface's Providers page.
- Free SMTP plan (checked 2026-12-19 in the account and at https://sendpulse.com/pricing/smtp): 12,000 emails a month, 50 an hour,
  2 sending domains, API included, no card. A new account starts in a demo mode (50 emails, 10 an hour, sent as SendPulse's own test
  address) until a domain and a sender address on it are verified in SendPulse.
- The month runs from the account's sign-up day, not from the 1st. Mailgate counts the hourly limit (ROT-020); the monthly cap is
  found by SendPulse's quota answer (SPL-005), after which rotation skips SendPulse until the hour ends and then tries again.
- Every sending domain must be verified in SendPulse by hand (Settings, Domain settings): SendPulse's API does not give the DKIM record,
  so the Domains page cannot set it up.
- Account settings to keep off (SendPulse SMTP, Settings, General): "Enable Tracking" (it rewrites every link through SendPulse's own
  domain) and "Mass emails" (it adds `Precedence: bulk`). Both were switched off on 2026-12-19.
- SendPulse answers one id for the whole message, so every recipient gets that id; its reports name the recipient (delivery.md DLV-009).
- The webhook is set up by hand in SendPulse (Account settings, Webhooks) with the SMTP events Delivered, Not delivered, Soft bounces,
  Hard bounces, Marked as spam and Unsubscribed.
- A 401, 403 or invalid sender is temporary on purpose: the owner can fix it, and the message waits.

## Security and privacy notes

The API key is sent only in a request header to SendPulse's HTTPS endpoint. It is stored encrypted (provider-setup.md) and is never
logged or stored in a message error. Error texts are cleaned of the recipients, Reply-To, subject, bodies, file names and key, and
shortened.

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner enters the API key (SendPulse: SMTP, Generate API key),
the limit and window (suggested: 50 an hour), the webhook secret and the sending domains (PRV-017).

## Verification

Unit tests drive the adapter through a fake HTTP handler; no test calls SendPulse. A real send is a manual check from the Providers
page's Send test (PRV-022) once the key is stored.

## Known limitations

- SendPulse documents no field list for its SMTP reports; what is confirmed is listed in webhooks.md (Known limitations).
- Which answer SendPulse gives when the hourly and when the monthly limit is reached is not documented separately; both are treated
  as quota exhausted (SPL-005), so after the monthly cap mailgate tries SendPulse once an hour until it sends again.
- A message without HTML gets a minimal HTML body made from its text (SPL-003).

## Change log

- 2026-12-21: Delivery reports by webhook (webhooks.md HOK-140 to HOK-142); SPL-012 reworded: a webhook secret is offered.
- 2026-12-19: Initial spec and implementation (SPL-001 to SPL-014), at the owner's request: a free plan with more than one sending domain, no card and no branding added to messages (provider-setup.md PRV-019).
