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
- **HOK-002** A request that fails verification MUST get 401 and change nothing. — tests: WebhookApiTests, BrevoWebhookReceiverTests, MailjetWebhookReceiverTests, MailtrapWebhookReceiverTests, ResendWebhookReceiverTests, Smtp2goWebhookReceiverTests, MailgunWebhookReceiverTests, MailerSendWebhookReceiverTests
- **HOK-003** A verified request whose body cannot be read MUST get 400 and change nothing. — tests: WebhookApiTests, BrevoWebhookReceiverTests, MailjetWebhookReceiverTests, MailtrapWebhookReceiverTests, ResendWebhookReceiverTests, Smtp2goWebhookReceiverTests, MailgunWebhookReceiverTests, MailerSendWebhookReceiverTests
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

Mailtrap (signature):

- **HOK-030** Mailtrap calls MUST be accepted only when the `Mailtrap-Signature` header equals the hex HMAC-SHA256 of the raw body keyed with the signing secret (any letter case, compared in constant time). — tests: MailtrapWebhookReceiverTests
- **HOK-031** Mailtrap events MUST be mapped: `delivery` to delivered, `soft bounce` (also `soft_bounce`) to soft bounce, `bounce` to hard bounce, `spam` (also `spam_complaint`) to complaint, `unsubscribe` to unsubscribed, `reject` to blocked; all other events MUST be ignored. — tests: MailtrapWebhookReceiverTests
- **HOK-032** A body MUST be accepted as `{"events":[…]}`, as one event object, or as JSON Lines; the recipient MUST come from `email`, the message id from `message_id`, the detail from `reason` or `response`, and the time from `timestamp`. — tests: MailtrapWebhookReceiverTests

Resend (Svix signature):

- **HOK-040** Resend calls MUST be accepted only with a valid Svix signature: the `svix-signature` header holds one or more space-separated `v1,<base64>` values, one of which MUST equal the base64 HMAC-SHA256, keyed with the base64-decoded part of the signing secret after `whsec_`, of `{svix-id}.{svix-timestamp}.{raw body}`. — tests: ResendWebhookReceiverTests
- **HOK-041** The `svix-timestamp` MUST be within 5 minutes of the current time, in either direction. — tests: ResendWebhookReceiverTests
- **HOK-042** Resend events MUST be mapped: `email.delivered` to delivered, `email.delivery_delayed` to deferred, `email.bounced` with bounce type `Permanent` to hard bounce and any other bounce to soft bounce, `email.complained` to complaint, `email.suppressed` to blocked; all other types MUST be ignored. — tests: ResendWebhookReceiverTests
- **HOK-043** The recipient MUST come from `data.to` (first entry), the message id from `data.email_id`, the detail from `data.bounce.message` and the time from `created_at`. — tests: ResendWebhookReceiverTests

SMTP2GO (shared secret):

- **HOK-060** SMTP2GO calls MUST be accepted only with the shared secret, in the same three forms as Brevo (SMTP2GO sends it as an `Authorization` header set on the webhook, or as Basic authentication in the URL). — tests: Smtp2goWebhookReceiverTests
- **HOK-061** SMTP2GO events MUST be mapped: `delivered` to delivered, `bounce` with `bounce` `hard` to hard bounce and any other bounce to soft bounce, `spam` to complaint, `unsubscribe` to unsubscribed, `reject` to blocked; all other events MUST be ignored. — tests: Smtp2goWebhookReceiverTests
- **HOK-062** The recipient MUST come from `rcpt`, the message id from `email_id`, the detail from `message` (or else `context`), and the time from `time`, read as Unix seconds or as an ISO 8601 date; a single object and an array MUST both be accepted. A form-encoded body MUST be treated as malformed. — tests: Smtp2goWebhookReceiverTests

Mailgun (signature):

- **HOK-070** Mailgun calls MUST be accepted only when `signature.signature` in the JSON body equals the hex HMAC-SHA256 of `signature.timestamp` followed by `signature.token` (no separator), keyed with the webhook signing key (any letter case, compared in constant time). A body whose signature cannot be read MUST be refused as unverified. — tests: MailgunWebhookReceiverTests
- **HOK-071** The `signature.timestamp` MUST be no more than 24 hours old and no more than 5 minutes ahead of the current time. — tests: MailgunWebhookReceiverTests
- **HOK-072** Mailgun events (`event-data.event`) MUST be mapped: `delivered` to delivered, `failed` with `severity` `permanent` to hard bounce and any other `failed` to soft bounce, `permanent_fail` to hard bounce, `temporary_fail` to soft bounce, `complained` to complaint, `unsubscribed` to unsubscribed, `rejected` to blocked; all other events MUST be ignored. — tests: MailgunWebhookReceiverTests
- **HOK-073** The recipient MUST come from `event-data.recipient`, the message id from `event-data.message.headers.message-id`, the detail from `delivery-status.message`, else `delivery-status.description`, else `reason`, and the time from `event-data.timestamp` (Unix seconds with a fraction). A verified body without an `event-data` object MUST be treated as malformed. — tests: MailgunWebhookReceiverTests

MailerSend (signature):

- **HOK-080** MailerSend calls MUST be accepted only when the `Signature` header equals the hex HMAC-SHA256 of the raw body keyed with the webhook's signing secret (any letter case, compared in constant time). — tests: MailerSendWebhookReceiverTests
- **HOK-081** MailerSend events (`type`) MUST be mapped: `activity.delivered` to delivered, `activity.deferred` to deferred, `activity.soft_bounced` to soft bounce, `activity.hard_bounced` to hard bounce, `activity.spam_complaint` to complaint, `activity.unsubscribed` to unsubscribed, `activity.suppressed` to blocked; all other types MUST be ignored. — tests: MailerSendWebhookReceiverTests
- **HOK-082** The recipient MUST come from `data.recipient` (else `data.email` as text, else `data.email.recipient.email`), the message id from `data.message_id` (else `data.email.message.id`), the detail from `data.meta.bounce_reason` (else `suppression_reason`, else `unsubscribe_reason`) and the time from `created_at`; a single object and an array MUST both be accepted. — tests: MailerSendWebhookReceiverTests

Startup:

- **HOK-050** The application MUST refuse to start when a webhook secret is set for a provider but is invalid (for Resend: not `whsec_` followed by base64), naming the setting. — tests: ApiStartupTests
- **HOK-051** A provider in the rotation without a webhook secret MUST still start, with a warning that its bounces will not be tracked, and its webhook URL MUST answer 404. — tests: ApiStartupTests, WebhookApiTests

## Behaviour and edge cases

- Webhook URL for each provider: `https://<your mailgate host>/webhooks/brevo`, `/webhooks/mailjet`, `/webhooks/mailtrap`, `/webhooks/resend`, `/webhooks/smtp2go`, `/webhooks/mailgun`, `/webhooks/mailersend`.
- Providers retry on any non-200 answer, so authenticated requests with unknown event types still get 200.
- A provider message id that matches nothing is not an error (the account may send other mail): suppression still applies.
- Mailtrap batches up to 500 events per request.
- Brevo and Mailjet do not sign requests. Put the shared secret in the webhook configuration (a custom header at Brevo, Basic
  authentication in the URL at Mailjet) and, where the proxy allows, also restrict the source IP addresses the providers publish.
- SMTP2GO does not sign requests either. Put the shared secret in the webhook's "Authorization header" field as
  `Bearer <secret>` and choose the JSON output type. The free plan allows one webhook.
- Opens and clicks are ignored.
- Elastic Email has no webhook endpoint: webhooks are not included on its free plan (see elasticemail.md).

## Security and privacy notes

Verification happens before any state change (for Mailgun the body is read first, because the signature is inside it). Shared
secrets and signatures are compared in constant time. The Svix timestamp check stops replays. Mailgun's window is a day,
because Mailgun warns that its webhooks can be delayed; a replayed genuine call within that day is harmless (HOK-007). Secrets come from configuration (environment variables or user-secrets) and are never logged. Failed
verification is logged with the provider name only.

## Configuration

- `Mailgate:Webhooks:Brevo:Secret`, `Mailgate:Webhooks:Mailjet:Secret`, `Mailgate:Webhooks:Smtp2go:Secret`: shared secrets.
- `Mailgate:Webhooks:Mailtrap:SigningSecret`: the webhook's signing secret from Mailtrap.
- `Mailgate:Webhooks:Resend:SigningSecret`: the `whsec_…` secret from Resend.
- `Mailgate:Webhooks:MailerSend:SigningSecret`: the webhook's signing secret from MailerSend.
- `Mailgate:Webhooks:Mailgun:SigningKey`: Mailgun's HTTP webhook signing key (Settings, API Security), not the API key.

A receiver exists only when its provider is in `Mailgate:Rotation:Providers` and its secret is set.

## Verification

Receiver unit tests use fixed payloads built from the providers' documentation and, for Resend, Svix's published test
vectors. API tests use the real HTTP pipeline with in-memory stores. Nothing here has been tried against a live provider.

## Known limitations

- Mailjet's payload field names and Brevo's and Mailtrap's message id formats are not confirmed by their documentation; parsing is
  tolerant, and suppression does not depend on matching ids.
- SMTP2GO's webhook time format and whether it sends one event or a list per call are not stated in its documentation; both
  forms are accepted.
- Mailgun's webhook body fields inside `event-data` (other than `event` and `timestamp`) are taken from its Events API, not
  from a documented webhook example; both `failed` with `severity` and the `permanent_fail`/`temporary_fail` names are accepted.
- MailerSend's pages disagree on where the recipient and message id sit (`data.recipient` and `data.message_id` in the version 2
  example, `data.email` and `data.email.message.id` elsewhere), so all are read. They also disagree on whether the test ping is
  signed with the webhook's secret or a fixed test secret; with the fixed one the ping gets 401.
- Whether Mailtrap's and Resend's webhook ids equal the ids returned when sending is unconfirmed, so delivery states may not attach.
- Brevo's custom webhook header is documented in its API but unproven here.
- No event history is kept, only the latest delivery state per message.
- Rate limiting of the webhook endpoint is per caller address, which behind a proxy is the proxy's address until forwarded-header
  handling is added.

## Change log

- 2026-12-12: Added MailerSend (HOK-080 to HOK-082).
- 2026-12-12: Noted that Elastic Email has no webhook endpoint (no requirement changed).
- 2026-12-12: Added Mailgun (HOK-070 to HOK-073).
- 2026-12-12: Added SMTP2GO (HOK-060 to HOK-062).
- 2026-12-04: Initial spec and implementation (HOK-001 to HOK-051).
