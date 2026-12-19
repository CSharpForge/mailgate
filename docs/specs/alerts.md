# Spec: Failure alerts to Discord

Status: Implemented
ID prefix: ALR
Owner area: src/Mailgate.Core/Alerts; src/Mailgate.Core/Queue/MessageDispatcher.cs; src/Mailgate.Core/Providers/ProviderRoster.cs; src/Mailgate.Infrastructure/Alerts; src/Mailgate.Api (Alerts pages, start-up import)

## Purpose

The owner wants to hear about failures without watching the admin interface. When mail fails or cannot be sent, mailgate posts a
short alert to each alert channel the owner set up on the admin interface's Alerts page. The only channel type today is a Discord
webhook; the page and the store are built so other types can be added as adapters. Alerts say what went wrong and where to look; they
never carry a recipient, a subject, a body or a key.

## Requirements

- **ALR-001** Alert channels MUST be stored in the database and set up on the admin Alerts page, and every change MUST apply to the next alert without a restart; with no enabled channel nothing is posted. When `Mailgate:Alerts:DiscordWebhookUrl` is set and no channel is stored, mailgate MUST import it once at start as an enabled Discord channel named `Discord`; afterwards the setting MUST be ignored with a warning naming it. A value that is not a Discord webhook URL MUST NOT be imported and MUST be logged as a warning naming the setting but not its value. — tests: AlertAdminTests, AlertsStartupTests
- **ALR-002** A message that fails for good (permanent failure, or its last retry) MUST raise an alert naming the site, the provider and the reason mailgate recorded, and saying to look at the Messages page. — tests: MessageDispatcherAlertTests
- **ALR-003** A provider that answers that its key or account needs attention MUST raise an alert naming the provider and its answer. — tests: MessageDispatcherAlertTests, ProviderAccountProblemTests
- **ALR-004** A message that waits because no provider may send for its domain, or because every provider that may is out of quota, MUST raise an alert naming the site and the From domain, and for quota the time the first one resets. A provider running out of its free quota MUST raise an alert naming it and when it resets. — tests: MessageDispatcherAlertTests
- **ALR-005** A stored provider that is left out of rotation (its keys cannot be decrypted, its type is no longer offered, or its adapter refuses its values) MUST raise an alert naming the provider and the reason the Providers page shows. — tests: ProviderRosterTests
- **ALR-006** An alert with the same subject (the same site and provider for failures; the same provider, domain or problem otherwise) MUST be posted at most once per hour; repeats in that hour MUST be counted and the count shown on the next post for that subject. — tests: AlertThrottleTests
- **ALR-007** Raising an alert MUST NOT delay or fail sending: alerts MUST be queued in memory (at most 100; when full, new ones are dropped and counted) and posted in the background to every enabled channel. — tests: AlertHubTests, MessageDispatcherAlertTests
- **ALR-008** A Discord post MUST be one embed (title at most 256 characters, description at most 4096) with `allowed_mentions` `{"parse": []}` so nobody is pinged, and the username `mailgate`. Alert text MUST NOT contain a recipient, a subject, a body, an API key or a channel's webhook URL. — tests: DiscordAlertSenderTests, MessageDispatcherAlertTests
- **ALR-009** A Discord 429 answer MUST be retried once after the `retry_after` seconds it gives (at most 60); a 404 answer MUST stop posting to that channel until it is edited or mailgate restarts, and the Alerts page MUST say that Discord no longer knows the webhook; any other failure MUST be logged as a warning and the alert dropped for that channel. Logs MUST NOT contain a webhook URL. — tests: DiscordAlertSenderTests, AlertHubTests
- **ALR-010** The Alerts page MUST list each channel with its name, type, whether it is enabled and any problem, and MUST offer per channel a button that posts a test alert to that channel only and says whether the post was accepted; each test MUST be recorded in the audit log as `alerts.tested` with the channel name. — tests: AlertAdminTests, AdminAlertsTests

- **ALR-011** Adding a channel MUST ask for its type (offered: Discord webhook), a name (1 to 100 characters, no control characters, not already used in any letter case) and its target (for Discord the webhook URL, which MUST be a Discord webhook URL as ALR-001 describes). A refused form MUST change nothing, MUST name the field, MUST keep what was typed except the target, and MUST make no audit entry. — tests: AlertAdminTests, AdminAlertsTests
- **ALR-012** A channel's target MUST be stored only encrypted with AES-256-GCM under `Mailgate:Secrets:Key`, MUST NOT be shown again (on edit an empty target keeps the stored one), and MUST NOT be logged or audited. A stored target that cannot be decrypted MUST leave the channel out of posting and show it as a problem on the Alerts page. — tests: SqlAlertChannelStoreTests, AlertAdminTests, AdminAlertsTests
- **ALR-013** Editing a channel MUST let the owner change its name, target and whether it is enabled; removing one MUST need a ticked confirmation naming it. Adding, editing and removing MUST be recorded in the audit log as `alerts.channel.added`, `alerts.channel.updated` and `alerts.channel.removed` with the channel name. — tests: AlertAdminTests, AdminAlertsTests
- **ALR-014** The admin navigation MUST have an Alerts section and the Overview page MUST link to it; every Alerts page and form MUST be behind the owner's sign-in, the admin network rules and the antiforgery token, as the other admin pages. — tests: AdminAlertsTests
- **ALR-015** A new domain problem (domains.md DOM-024) MUST raise an alert naming the domain and the problem, grouped for ALR-006 by the domain and the problem's code. — tests: DomainHealthMonitorTests

## Behaviour and edge cases

- A Discord webhook is created by the owner in Discord (channel settings, Integrations, Webhooks) and entered on the Alerts page. It is a
  secret: anyone with it can post to the channel. `ALERTS_DISCORD_WEBHOOK_URL` in `.env` is only a one-time import (ALR-001).
- Throttling (ALR-006) is shared by all channels: an alert is posted to every channel or to none.
- Alerts are a notice, not a log: the Messages page and the audit log remain the record. An alert dropped because Discord was
  unreachable is not posted again.
- Bounces and complaints reported by provider webhooks are not alerts; they are normal and are handled by the suppression list.

## Security and privacy notes

- A webhook URL is stored encrypted and only sent to Discord over HTTPS. It is never logged, shown again or audited.
- Alert text is built only from the site id, provider name, domain, times and the provider's answer that mailgate already keeps
  cleaned of recipients, subjects, bodies and keys (PRV and adapter specs).

## Configuration

- Nothing is required. Channels are data, set up on the Alerts page.
- `Mailgate:Alerts:DiscordWebhookUrl` (optional, `ALERTS_DISCORD_WEBHOOK_URL` in `.env`): imported once as a channel when none exists (ALR-001); remove it afterwards.

## Verification

Unit tests drive the dispatcher, the roster, the throttle, the hub and the channel rules with doubles, the Discord sender through a fake
HTTP handler, the store against SQL Server, and the pages through the test host with a fake channel type; no test calls Discord. On the
server the owner presses a channel's Test button on the Alerts page and sees the post in the channel.

## Known limitations

- Only Discord webhooks are offered as a channel type.
- Throttling is kept in memory: a restart may post an alert again within the hour.

## Change log

- 2026-12-18: New ALR-015: alerts for new domain problems found by the domain health check (domains.md DOM-024).
- 2026-12-13: At the owner's request alerts are their own admin section and channels are set up there without a restart: ALR-001, ALR-007 to ALR-010 reworded; new ALR-011 to ALR-014. The webhook setting is now a one-time import.
- 2026-12-13: New spec, at the owner's request: failures are posted to a Discord channel (ALR-001 to ALR-010).
