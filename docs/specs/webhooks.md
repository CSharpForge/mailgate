# Spec: Provider webhooks

Status: Implemented
ID prefix: HOK
Owner area: src/Mailgate.Core/Webhooks; src/Mailgate.Infrastructure/Providers/*/*WebhookReceiver; src/Mailgate.Api (endpoint)

## Purpose

After a provider accepts a message it reports what happened (delivered, bounced, spam complaint, unsubscribed) by calling
a URL on mailgate. Webhooks verify that the call really came from the provider, turn it into mailgate's own events,
update the message's delivery state (see delivery.md) and add addresses to the suppression list (see suppression.md).

## Requirements

Endpoint and processing:

- **HOK-001** `POST /webhooks/{provider}` MUST answer 404 when no receiver is configured for that provider. — tests: WebhookApiTests
- **HOK-002** A request that fails verification MUST get 401 and change nothing. — tests: WebhookApiTests, BrevoWebhookReceiverTests, MailjetWebhookReceiverTests, ResendWebhookReceiverTests, AhaSendWebhookReceiverTests, MailerooWebhookReceiverTests, EmailitWebhookReceiverTests, ZeptoMailWebhookReceiverTests
- **HOK-003** A verified request whose body cannot be read MUST get 400 and change nothing. — tests: WebhookApiTests, BrevoWebhookReceiverTests, MailjetWebhookReceiverTests, ResendWebhookReceiverTests, AhaSendWebhookReceiverTests, MailerooWebhookReceiverTests, EmailitWebhookReceiverTests, ZeptoMailWebhookReceiverTests
- **HOK-004** A verified request MUST get 200 once its events are processed, including requests with only event types mailgate ignores (opens, clicks, sent). — tests: WebhookApiTests
- **HOK-005** Each event MUST update the delivery state of the message with that provider and provider message id when there is one, and MUST add the recipient to the suppression list when the policy says so, even when no message matches. — tests: DeliveryEventProcessorTests, WebhookApiTests
- **HOK-006** The delivery detail MUST NOT contain the recipient address. — tests: DeliveryEventProcessorTests
- **HOK-007** Repeated and out-of-order events MUST be harmless. — tests: DeliveryEventProcessorTests
- **HOK-008** When the database fails, the request MUST get a server error so the provider retries. — tests: WebhookApiTests

Brevo (shared secret):

- **HOK-010** Brevo calls MUST be accepted only with the shared secret, sent as the header `X-Webhook-Token`, as `Authorization: Bearer <secret>` or as the password of `Authorization: Basic`. — tests: BrevoWebhookReceiverTests
- **HOK-011** Brevo events MUST be mapped: `delivered` to delivered, `deferred` to deferred, `soft_bounce` to soft bounce, `hard_bounce` to hard bounce, `invalid_email` to invalid address, `blocked` to blocked, `spam` to complaint, `unsubscribed` to unsubscribed; all other events MUST be ignored. — tests: BrevoWebhookReceiverTests
- **HOK-012** The recipient MUST come from `email`, the message id from `message-id`, the detail from `reason`, and the time from `ts_event` (seconds) or else `ts`; a single object and an array of objects MUST both be accepted. — tests: BrevoWebhookReceiverTests

Mailjet (shared secret):

- **HOK-020** Mailjet calls MUST be accepted only with the shared secret, in the same three forms as Brevo (Basic authentication is what Mailjet uses). — tests: MailjetWebhookReceiverTests
- **HOK-021** Mailjet events MUST be mapped: `sent` to delivered, `bounce` with `hard_bounce` true to hard bounce and otherwise to soft bounce, `blocked` to blocked, `spam` to complaint, `unsub` to unsubscribed; all other events MUST be ignored. — tests: MailjetWebhookReceiverTests
- **HOK-022** The recipient MUST come from `email`, the message id from `MessageID`, the detail from `error` (with `error_related_to`), and the time from `time`; a single object and an array MUST both be accepted. — tests: MailjetWebhookReceiverTests

Mailtrap (signature; removed 2026-12-13 with the Mailtrap adapter, PRV-019):

- **HOK-030** ~~Mailtrap calls MUST be accepted only when the `Mailtrap-Signature` header equals the hex HMAC-SHA256 of the raw body keyed with the signing secret (any letter case, compared in constant time).~~ (removed 2026-12-13) — tests: manual
- **HOK-031** ~~Mailtrap events MUST be mapped: `delivery` to delivered, `soft bounce` (also `soft_bounce`) to soft bounce, `bounce` to hard bounce, `spam` (also `spam_complaint`) to complaint, `unsubscribe` to unsubscribed, `reject` to blocked; all other events MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-032** ~~A body MUST be accepted as `{"events":[…]}`, as one event object, or as JSON Lines; the recipient MUST come from `email`, the message id from `message_id`, the detail from `reason` or `response`, and the time from `timestamp`.~~ (removed 2026-12-13) — tests: manual

Resend (Svix signature):

- **HOK-040** Resend calls MUST be accepted only with a valid Svix signature: the `svix-signature` header holds one or more space-separated `v1,<base64>` values, one of which MUST equal the base64 HMAC-SHA256, keyed with the base64-decoded part of the signing secret after `whsec_`, of `{svix-id}.{svix-timestamp}.{raw body}`. — tests: ResendWebhookReceiverTests
- **HOK-041** The `svix-timestamp` MUST be within 5 minutes of the current time, in either direction. — tests: ResendWebhookReceiverTests
- **HOK-042** Resend events MUST be mapped: `email.delivered` to delivered, `email.delivery_delayed` to deferred, `email.bounced` with bounce type `Permanent` to hard bounce and any other bounce to soft bounce, `email.complained` to complaint, `email.suppressed` to blocked; all other types MUST be ignored. — tests: ResendWebhookReceiverTests
- **HOK-043** The recipient MUST come from `data.to` (first entry), the message id from `data.email_id`, the detail from `data.bounce.message` and the time from `created_at`. — tests: ResendWebhookReceiverTests

SMTP2GO (removed 2026-12-13, kept for its IDs):

- **HOK-060** ~~SMTP2GO calls MUST be accepted only with the shared secret, in the same three forms as Brevo (SMTP2GO sends it as an `Authorization` header set on the webhook, or as Basic authentication in the URL).~~ (removed 2026-12-13) — tests: manual
- **HOK-061** ~~SMTP2GO events MUST be mapped: `delivered` to delivered, `bounce` with `bounce` `hard` to hard bounce and any other bounce to soft bounce, `spam` to complaint, `unsubscribe` to unsubscribed, `reject` to blocked; all other events MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-062** ~~The recipient MUST come from `rcpt`, the message id from `email_id`, the detail from `message` (or else `context`), and the time from `time`, read as Unix seconds or as an ISO 8601 date; a single object and an array MUST both be accepted. A form-encoded body MUST be treated as malformed.~~ (removed 2026-12-13) — tests: manual

Mailgun (signature; removed 2026-12-13 with the Mailgun adapter, PRV-019):

- **HOK-070** ~~Mailgun calls MUST be accepted only when `signature.signature` in the JSON body equals the hex HMAC-SHA256 of `signature.timestamp` followed by `signature.token` (no separator), keyed with the webhook signing key (any letter case, compared in constant time). A body whose signature cannot be read MUST be refused as unverified.~~ (removed 2026-12-13) — tests: manual
- **HOK-071** ~~The `signature.timestamp` MUST be no more than 24 hours old and no more than 5 minutes ahead of the current time.~~ (removed 2026-12-13) — tests: manual
- **HOK-072** ~~Mailgun events (`event-data.event`) MUST be mapped: `delivered` to delivered, `failed` with `severity` `permanent` to hard bounce and any other `failed` to soft bounce, `permanent_fail` to hard bounce, `temporary_fail` to soft bounce, `complained` to complaint, `unsubscribed` to unsubscribed, `rejected` to blocked; all other events MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-073** ~~The recipient MUST come from `event-data.recipient`, the message id from `event-data.message.headers.message-id`, the detail from `delivery-status.message`, else `delivery-status.description`, else `reason`, and the time from `event-data.timestamp` (Unix seconds with a fraction). A verified body without an `event-data` object MUST be treated as malformed.~~ (removed 2026-12-13) — tests: manual

MailerSend (signature; removed 2026-12-13 with the MailerSend adapter, PRV-019):

- **HOK-080** ~~MailerSend calls MUST be accepted only when the `Signature` header equals the hex HMAC-SHA256 of the raw body keyed with the webhook's signing secret (any letter case, compared in constant time).~~ (removed 2026-12-13) — tests: manual
- **HOK-081** ~~MailerSend events (`type`) MUST be mapped: `activity.delivered` to delivered, `activity.deferred` to deferred, `activity.soft_bounced` to soft bounce, `activity.hard_bounced` to hard bounce, `activity.spam_complaint` to complaint, `activity.unsubscribed` to unsubscribed, `activity.suppressed` to blocked; all other types MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-082** ~~The recipient MUST come from `data.recipient` (else `data.email` as text, else `data.email.recipient.email`), the message id from `data.message_id` (else `data.email.message.id`), the detail from `data.meta.bounce_reason` (else `suppression_reason`, else `unsubscribe_reason`) and the time from `created_at`; a single object and an array MUST both be accepted.~~ (removed 2026-12-13) — tests: manual

Sweego (removed 2026-12-13, kept for its IDs):

- **HOK-090** ~~Sweego calls MUST be accepted only when the `webhook-signature` header equals the base64 HMAC-SHA256, keyed with the base64-decoded webhook secret, of `{webhook-id}.{webhook-timestamp}.{raw body}` (compared in constant time).~~ (removed 2026-12-13) — tests: manual
- **HOK-091** ~~The `webhook-timestamp` (Unix seconds) MUST be no more than 6 hours old and no more than 5 minutes ahead of the current time.~~ (removed 2026-12-13) — tests: manual
- **HOK-092** ~~Sweego events (`event_type`) MUST be mapped: `delivered` to delivered, `soft_bounce` to soft bounce, `hard_bounce` to hard bounce, `complaint` to complaint, `list_unsub` to unsubscribed; all other events (sent, opens, clicks, inbound, SMS) MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-093** ~~The recipient MUST come from `recipient`, the message id from `swg_uid`, the detail from `details` and the time from `timestamp` (ISO 8601); a single object and an array MUST both be accepted.~~ (removed 2026-12-13) — tests: manual

AhaSend (signature):

- **HOK-100** AhaSend calls MUST be accepted only when one of the space-separated `v1,<base64>` values of `webhook-signature` equals the base64 HMAC-SHA256, keyed with the webhook secret's own UTF-8 bytes (it starts with `aha-whsec-` and is not base64-decoded), of `{webhook-id}.{webhook-timestamp}.{raw body}` (compared in constant time). — tests: AhaSendWebhookReceiverTests
- **HOK-101** The `webhook-timestamp` MUST be within 5 minutes of the current time, in either direction. — tests: AhaSendWebhookReceiverTests
- **HOK-102** AhaSend events (`type`) MUST be mapped: `message.delivered` to delivered, `message.transient_error` to deferred, `message.bounced` to hard bounce, `message.failed` to soft bounce, `message.suppressed` to blocked, `message.complained` to complaint, `message.unsubscribed` to unsubscribed; all other types MUST be ignored. — tests: AhaSendWebhookReceiverTests
- **HOK-103** The recipient MUST come from `data.recipient`, the message id from `data.id`, the detail from `data.delivery_attempt.response` (else its `description`, else `data.reason`) and the time from `timestamp`; a body that is not one JSON object MUST be treated as malformed. — tests: AhaSendWebhookReceiverTests

Maileroo (signature):

- **HOK-110** Maileroo calls MUST be accepted only when `x-maileroo-signature` equals the hex HMAC-SHA256 of the raw body keyed with the webhook secret (any letter case, compared in constant time). — tests: MailerooWebhookReceiverTests
- **HOK-111** Maileroo events (`event_type`) MUST be mapped: `delivered` to delivered, `deferred` to deferred, `failed` (Maileroo's permanent failure, its bounce) to hard bounce, `rejected` to blocked, `complained` to complaint; all other events MUST be ignored. — tests: MailerooWebhookReceiverTests
- **HOK-112** The recipient MUST come from `event_data.to` (text, or the first entry of a list), the message id from `message_reference_id`, the detail from `event_data.reason` (else `reject_reason`) and the time from `event_time` (Unix seconds, else `inserted_at`); a single object and an array MUST both be accepted. — tests: MailerooWebhookReceiverTests

Emailit (signature):

- **HOK-130** Emailit calls MUST be accepted only when `X-Emailit-Signature` equals the hex HMAC-SHA256 (any letter case, compared in constant time), keyed with the whole webhook secret as UTF-8 text (it starts with `whsec_`; the prefix is kept and nothing is decoded), of `{X-Emailit-Timestamp}.{raw body}`. — tests: EmailitWebhookReceiverTests
- **HOK-131** The `X-Emailit-Timestamp` (Unix seconds) MUST be within 5 minutes of the current time, in either direction. — tests: EmailitWebhookReceiverTests
- **HOK-132** Emailit events (`type`) MUST be mapped: `email.delivered` to delivered, `email.attempted` to deferred, `email.bounced` to hard bounce, `email.complained` to complaint, `email.suppressed`, `email.rejected` and `email.held` to blocked, `email.unsubscribed` to unsubscribed; all other types MUST be ignored, `email.failed` included (it is about a bounce message Emailit could not read, not about a sent email). — tests: EmailitWebhookReceiverTests
- **HOK-133** The email MUST be read from `data.object` (else the top-level `object`): the recipient from `to`, the message id from `id`, the detail from `smtp_response` and the time from `updated_at` (else `created_at`). A body that is an array of events or one event MUST be accepted; anything else MUST be treated as malformed. — tests: EmailitWebhookReceiverTests

ZeptoMail (shared secret):

- **HOK-140** ZeptoMail calls MUST be accepted only with the shared secret, in the same three forms as Brevo (the owner adds it to the ZeptoMail webhook as an authorization header named `X-Webhook-Token`). — tests: ZeptoMailWebhookReceiverTests
- **HOK-141** ZeptoMail events MUST be mapped by `event_name` (one text, or the first text of a list), else by `event_message.event_data.object`: `hardbounce` to hard bounce, `softbounce` to soft bounce, `fbl_compliant` and `fbl_complaint` (ZeptoMail spells it both ways) to complaint, `email_delivered` and `delivered` to delivered; all other events (opens, clicks) MUST be ignored. — tests: ZeptoMailWebhookReceiverTests
- **HOK-142** `event_message` and its `event_data` and `details` MAY each be one object or a list; every detail MUST give one event, with the recipient from the detail's `bounced_recipient` (else its `to`), and only when the detail names none, from `email_info.to` when that lists exactly one address. The detail MUST come from the detail's `diagnostic_message` (else `reason`) and the time from its `time` (else `email_info.processed_time`). — tests: ZeptoMailWebhookReceiverTests
- **HOK-143** The message id MUST come from `event_message.request_id`, the id the send answered with (zeptomail.md ZPM-003). A body that is one JSON object or a list of them MUST be accepted; anything else MUST be treated as malformed. — tests: ZeptoMailWebhookReceiverTests

Postmark (removed 2026-12-13, kept for its IDs):

- **HOK-120** ~~Postmark calls MUST be accepted only with the shared secret, in the same three forms as Brevo (Postmark sends it as Basic authentication in the webhook URL; it does not sign webhooks).~~ (removed 2026-12-13) — tests: manual
- **HOK-121** ~~`Bounce` records MUST be mapped by `Type`: `HardBounce` to hard bounce, `BadEmailAddress` to invalid address, `SoftBounce`, `Transient` and `DnsError` to soft bounce, `Blocked`, `ManuallyDeactivated` and `DMARCPolicy` to blocked, `Unsubscribe` to unsubscribed; other types MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-122** ~~`SpamComplaint` MUST be a complaint, `Delivery` delivered, and `SubscriptionChange` an unsubscribe only when `SuppressSending` is true and `SuppressionReason` is `ManualSuppression`; other record types (opens, clicks) MUST be ignored.~~ (removed 2026-12-13) — tests: manual
- **HOK-123** ~~The message id MUST come from `MessageID`, the recipient from `Email` (bounces, complaints) or `Recipient` (deliveries, subscription changes), the detail from `Details` (else `Description`) and the time from `BouncedAt`, `DeliveredAt` or `ChangedAt`.~~ (removed 2026-12-13) — tests: manual

Startup:

- **HOK-050** The application MUST refuse to start when a webhook secret is set for a provider but is invalid (for Resend: not `whsec_` followed by base64), naming the setting. — tests: ApiStartupTests
- **HOK-051** A provider in the rotation without a webhook secret MUST still start, with a warning that its bounces will not be tracked, and its webhook URL MUST answer 404. — tests: ApiStartupTests, WebhookApiTests

## Behaviour and edge cases

- Webhook URL for each provider: `https://<your mailgate host>/webhooks/brevo`, `/webhooks/mailjet`, `/webhooks/resend`, `/webhooks/ahasend`, `/webhooks/maileroo`, `/webhooks/emailit`, `/webhooks/zeptomail`.
- Providers retry on any non-200 answer, so authenticated requests with unknown event types still get 200.
- A provider message id that matches nothing is not an error (the account may send other mail): suppression still applies.
- Brevo and Mailjet do not sign requests. Put the shared secret in the webhook configuration (a custom header at Brevo, Basic
  authentication in the URL at Mailjet) and, where the proxy allows, also restrict the source IP addresses the providers publish.
- Opens and clicks are ignored.
- ZeptoMail can also sign calls (`producer-signature`), but its published description of what is signed and of the timestamp is
  incomplete, so mailgate uses the authorization header ZeptoMail's webhook form lets the owner set, as for Brevo.
- Maileroo's calls carry no timestamp, so a recorded call could be replayed; a repeat is harmless (HOK-007). AhaSend retries 6 times over about 16 minutes, Maileroo 8 times over about 14 hours.
  Its webhook window is therefore 6 hours (HOK-091): the documentation does not say whether a retry carries a new timestamp.

## Security and privacy notes

Verification happens before any state change. Shared
secrets and signatures are compared in constant time. The Svix timestamp check stops replays. Secrets are stored encrypted in the database (provider-setup.md) and are never logged. Failed
verification is logged with the provider name only.

## Configuration

Each provider's webhook secret is entered on the admin interface's Providers page and stored encrypted (provider-setup.md): Brevo and Mailjet use a shared secret the owner makes up; Resend its `whsec_…` secret; AhaSend its `aha-whsec-…` secret; Maileroo its shared secret; Emailit its `whsec_…` secret; ZeptoMail a shared secret the owner makes up.

A receiver exists only when its provider is set up, its stored values can be read, and it has a webhook secret (PRV-016). Changes apply to the next call.

## Verification

Receiver unit tests use fixed payloads built from the providers' documentation and, for Resend, Svix's published test
vectors. API tests use the real HTTP pipeline with in-memory stores. Nothing here has been tried against a live provider.

## Known limitations

- Mailjet's payload field names and Brevo's message id formats are not confirmed by their documentation; parsing is
  tolerant, and suppression does not depend on matching ids.
- Whether Resend's webhook ids equal the ids returned when sending is unconfirmed, so delivery states may not attach.
- Brevo's custom webhook header is documented in its API but unproven here.
- ZeptoMail documents its bounce and complaint fields but gives no complete sample and no literal event names; the names in HOK-141
  come from ZeptoMail's field descriptions and from other projects' receivers, and parsing is tolerant (HOK-142).
- No event history is kept, only the latest delivery state per message.
- Rate limiting of the webhook endpoint is per caller address, which behind a proxy is the proxy's address until forwarded-header
  handling is added.

## Change log

- 2026-12-21: Added ZeptoMail (HOK-140 to HOK-143); its receiver is cited by HOK-002 and HOK-003.
- 2026-12-19: Added Emailit (HOK-130 to HOK-133); its receiver is cited by HOK-002 and HOK-003.
- 2026-12-13: Postmark removed at the owner's request (provider-setup.md PRV-019): HOK-120 to HOK-123 struck through; its receiver tests are no longer cited.
- 2026-12-13: Sweego removed at the owner's request (provider-setup.md PRV-019): HOK-090 to HOK-093 struck through; its receiver tests are no longer cited.
- 2026-12-13: SMTP2GO removed at the owner's request (provider-setup.md PRV-019): HOK-060 to HOK-062 struck through; its receiver tests are no longer cited.
- 2026-12-13: Elastic Email removed from mailgate (provider-setup.md PRV-019); no requirement changed.
- 2026-12-13: Added AhaSend (HOK-100 to HOK-103), Maileroo (HOK-110 to HOK-112) and Postmark (HOK-120 to HOK-123); their receivers are cited by HOK-002 and HOK-003.
- 2026-12-13: Added Sweego (HOK-090 to HOK-093); its receiver is cited by HOK-002 and HOK-003.
- 2026-12-13: Mailtrap, Mailgun and MailerSend removed at the owner's request (provider-setup.md PRV-019): HOK-030 to HOK-032, HOK-070 to HOK-073 and HOK-080 to HOK-082 struck through; their receivers dropped from HOK-002 and HOK-003.
- 2026-12-12: Added MailerSend (HOK-080 to HOK-082).
- 2026-12-12: Noted that Elastic Email has no webhook endpoint (no requirement changed).
- 2026-12-12: Added Mailgun (HOK-070 to HOK-073).
- 2026-12-12: Added SMTP2GO (HOK-060 to HOK-062).
- 2026-12-04: Initial spec and implementation (HOK-001 to HOK-051).
- 2026-12-12: Webhook secrets moved from configuration to the Providers page (provider-setup.md, PRV-016). No requirement changed.
