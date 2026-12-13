# Spec: Failure alerts to Discord

Status: Implemented
ID prefix: ALR
Owner area: src/Mailgate.Core/Alerts; src/Mailgate.Core/Queue/MessageDispatcher.cs; src/Mailgate.Core/Providers/ProviderRoster.cs; src/Mailgate.Infrastructure/Alerts; src/Mailgate.Api (configuration, Overview page)

## Purpose

The owner wants to hear about failures without watching the admin interface. When mail fails or cannot be sent, mailgate posts a
short alert to a Discord channel through a Discord webhook the owner created. Alerts say what went wrong and where to look; they
never carry a recipient, a subject, a body or a key.

## Requirements

- **ALR-001** When `Mailgate:Alerts:DiscordWebhookUrl` is set, mailgate MUST post alerts to it; when it is empty, it MUST post nothing and start as usual. A value that is not an `https://discord.com/api/webhooks/…` (or `discordapp.com`, `ptb.discord.com`, `canary.discord.com`) URL MUST stop the start, naming the setting but not its value. — tests: DiscordAlertSinkTests, ApiStartupTests
- **ALR-002** A message that fails for good (permanent failure, or its last retry) MUST raise an alert naming the site, the provider and the reason mailgate recorded, and saying to look at the Messages page. — tests: MessageDispatcherAlertTests
- **ALR-003** A provider that answers that its key or account needs attention MUST raise an alert naming the provider and its answer. — tests: MessageDispatcherAlertTests, ProviderAccountProblemTests
- **ALR-004** A message that waits because no provider may send for its domain, or because every provider that may is out of quota, MUST raise an alert naming the site and the From domain, and for quota the time the first one resets. A provider running out of its free quota MUST raise an alert naming it and when it resets. — tests: MessageDispatcherAlertTests
- **ALR-005** A stored provider that is left out of rotation (its keys cannot be decrypted, its type is no longer offered, or its adapter refuses its values) MUST raise an alert naming the provider and the reason the Providers page shows. — tests: ProviderRosterTests
- **ALR-006** An alert with the same subject (the same site and provider for failures; the same provider, domain or problem otherwise) MUST be posted at most once per hour; repeats in that hour MUST be counted and the count shown on the next post for that subject. — tests: AlertThrottleTests
- **ALR-007** Raising an alert MUST NOT delay or fail sending: alerts MUST be queued in memory (at most 100; when full, new ones are dropped and counted) and posted in the background. — tests: DiscordAlertSinkTests, MessageDispatcherAlertTests
- **ALR-008** A post MUST be one Discord embed (title at most 256 characters, description at most 4096) with `allowed_mentions` `{"parse": []}` so nobody is pinged, and the username `mailgate`. Alert text MUST NOT contain a recipient, a subject, a body, an API key or the webhook URL. — tests: DiscordAlertSinkTests, MessageDispatcherAlertTests
- **ALR-009** A 429 answer MUST be retried once after the `retry_after` seconds it gives (at most 60); a 404 answer MUST stop all posting until mailgate restarts, with one log warning; any other failure MUST be logged as a warning and the alert dropped. Logs MUST NOT contain the webhook URL. — tests: DiscordAlertSinkTests
- **ALR-010** The Overview page MUST show whether Discord alerts are on, and when they are, MUST offer a button that posts a test alert, recorded in the audit log as `alerts.tested`. — tests: AdminAlertsTests

## Behaviour and edge cases

- The webhook is created by the owner in Discord (channel settings, Integrations, Webhooks) and given to mailgate as configuration
  (`ALERTS_DISCORD_WEBHOOK_URL` in `.env`). It is a secret: anyone with it can post to the channel.
- Alerts are a notice, not a log: the Messages page and the audit log remain the record. An alert dropped because Discord was
  unreachable is not posted again.
- Bounces and complaints reported by provider webhooks are not alerts; they are normal and are handled by the suppression list.

## Security and privacy notes

- The webhook URL is read from configuration and only sent to Discord over HTTPS. It is never logged, shown or audited.
- Alert text is built only from the site id, provider name, domain, times and the provider's answer that mailgate already keeps
  cleaned of recipients, subjects, bodies and keys (PRV and adapter specs).

## Configuration

- `Mailgate:Alerts:DiscordWebhookUrl` (optional): in Docker, `ALERTS_DISCORD_WEBHOOK_URL` in `.env`. Empty means no alerts.

## Verification

Unit tests drive the dispatcher, the roster and the throttle with doubles, and the Discord sender through a fake HTTP handler; no
test calls Discord. On the server the owner presses "Send a test alert" on the Overview page and sees it in the channel.

## Known limitations

- Only Discord is supported.
- Throttling is kept in memory: a restart may post an alert again within the hour.

## Change log

- 2026-12-13: New spec, at the owner's request: failures are posted to a Discord channel (ALR-001 to ALR-010).
