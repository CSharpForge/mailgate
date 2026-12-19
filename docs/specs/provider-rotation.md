# Spec: Provider rotation

Status: Implemented
ID prefix: ROT
Owner area: src/Mailgate.Core/Rotation; src/Mailgate.Core/Providers (domain filter); src/Mailgate.Infrastructure/Rotation (SQL Server store)

## Purpose

mailgate sends through free email-provider tiers only. Each provider allows a limited number of messages per
hour, day or month. Provider rotation decides which provider sends the next message: among the providers that may send
for the message's domain it prefers the one that serves the fewest domains, keeps using it until its free quota is used
up, then moves to the next, and returns to it when its quota resets. Using the least shared providers first keeps the
quota of the widely shared ones for the domains that have fewer providers.

## Requirements

- **ROT-001** The selector MUST return the first provider, in the order it is given (ROT-019 sets that order for a message), that still has quota left. — tests: ProviderSelectorTests
- **ROT-002** A provider MUST keep being chosen until its last message of quota is used, and the next provider MUST be chosen once its quota is used up. — tests: ProviderSelectorTests
- **ROT-003** A daily quota MUST reset at 00:00 UTC. — tests: ProviderSelectorTests
- **ROT-004** A monthly quota MUST reset at 00:00 UTC on the first day of the next month. — tests: ProviderSelectorTests
- **ROT-005** When a provider reports a quota or rate-limit error, the selector MUST skip that provider until its current window ends. — tests: ProviderSelectorTests
- **ROT-006** When every provider is used up, the selector MUST return no provider and the time the earliest quota resets. — tests: ProviderSelectorTests
- **ROT-007** Usage MUST be counted separately for each provider. — tests: ProviderSelectorTests
- **ROT-008** The selector MUST reject duplicate provider names. With no providers at all it MUST return no provider and no reset time (the dispatcher then waits for one to be set up, PRV-003). — tests: ProviderSelectorTests
- **ROT-009** Recording a send or a quota error for an unknown provider MUST fail. — tests: ProviderSelectorTests
- **ROT-010** A quota limit, when set, MUST be at least 1. A provider MAY have no limit. — tests: ProviderSelectorTests
- **ROT-014** A provider without a limit MUST stay available however many messages it has sent, until it reports a quota or rate-limit error; it MUST then be skipped until its window ends (ROT-005). Its sends MUST still be counted. — tests: ProviderSelectorTests
- **ROT-015** A provider with sending domains (provider-setup.md PRV-017) MUST be chosen only for a message whose From address (its site's) is on one of those domains, compared without regard to case; a subdomain is a different domain. A provider without sending domains MUST NOT be chosen for any message (it is kept for later use). Order and quotas (ROT-001 to ROT-007) apply among the providers that may send. — tests: ProviderRosterTests
- **ROT-016** When no provider may send for a message's domain, the selector MUST return no provider and no reset time, so the message waits as when no provider is set up (PRV-003). When some may but all are used up, it MUST return the earliest reset among them (ROT-006). — tests: ProviderRosterTests, MessageDispatcherTests
- **ROT-017** A message counts once per recipient (To, CC and BCC, send-api.md API-017): a provider MUST be chosen only when its used count plus the message's recipients stays within its limit, and sending MUST add that many to its count. A provider whose limit is smaller than the message's recipients MUST be left out for that message without a reset time. — tests: ProviderSelectorTests, ProviderRosterTests, MessageDispatcherTests
- **ROT-018** Adding several sends at once MUST add them in one step, so concurrent sends lose no count. — tests: SqlUsageStoreTests
- **ROT-019** Among the providers that may send for a message (ROT-015), the one with the fewest sending domains MUST be tried first, then the others by their number of sending domains, ascending. Providers with the same number MUST keep the configured order. — tests: ProviderRosterTests
- **ROT-020** An hourly quota MUST reset at the start of every UTC hour, and a provider with an hourly window that reports a quota error MUST be skipped until that hour ends (ROT-005). — tests: ProviderSelectorTests

Persistence (SQL Server):

- **ROT-011** Usage counts MUST be stored per provider and window, start at zero, and survive a restart. — tests: SqlUsageStoreTests
- **ROT-012** Concurrent increments MUST NOT lose counts. — tests: SqlUsageStoreTests
- **ROT-013** A provider's "exhausted until" time MUST be stored, read back, and replaced by a newer value. — tests: SqlUsageStoreTests

## Behaviour and edge cases

- The configured order (the Providers page) only breaks ties: the number of sending domains comes first (ROT-019). A provider is preferred whenever it has quota.
- Windows are computed in UTC, not in the provider's own time zone. A provider that resets at another hour will
  report a quota error (ROT-005) before our count reaches its limit, and the selector moves on. Per-provider reset
  offsets are a future change.
- The local count is a best guess. The provider's own error is the source of truth, which is why ROT-005 exists.
- A message is not dropped when nothing is available. The caller keeps it queued and retries at the time ROT-006
  returns (see the queue spec, when written).
- Names are compared case-insensitively.
- The domain filter narrows the list before the selector runs; the selector itself is unchanged and never sees addresses.

## Security and privacy notes

The selector handles provider names and counts only. It never sees message content, recipients or API keys. The domain filter sees the
From address only (the site's), never the recipient.

## Configuration

The provider list, order and quotas are set up in the admin interface and stored in the database (provider-setup.md); rotation reads the current list at each send. Quotas must be taken from
each vendor's own pricing page when the provider is added. Nothing is hard-coded in Core.

## Verification

Unit tests in `tests/Mailgate.Core.Tests/Rotation` using a fake clock and an in-memory usage store. The SQL Server
usage store is verified by integration tests against a real SQL Server container.

## Known limitations

- Concurrent senders could slightly overshoot a quota between reading and recording; the provider's error then
  triggers failover (ROT-005).
- Hourly, daily and monthly windows exist; per-minute limits are not modelled. A provider has one window: one with both an hourly and a monthly limit (SendPulse) is counted by the hour, and its monthly cap is found by its quota error, after which it is skipped until the hour ends and tried again.
- ROT-019 counts domains, not quota: a provider with few domains but a small quota still goes first.

## Change log

- 2026-12-19: At the owner's request: a provider without sending domains is no longer chosen for any message (ROT-015, ROT-019 reworded); each domain has at most 2 providers (provider-setup.md PRV-028).
- 2026-12-19: At the owner's request: new ROT-019 (providers with the fewest sending domains are tried first; the configured order breaks ties; ROT-001 reworded) and ROT-020 (an hourly window, for SendPulse's 50 an hour).
- 2026-12-18: New ROT-017 and ROT-018: a message with several recipients counts once per recipient against the free quota.
- 2026-12-13: ROT-015 reworded: there is no shared From address (provider-setup.md PRV-004 removed).
- 2026-12-04: Initial spec and implementation (ROT-001 to ROT-010).
- 2026-12-04: Added SQL Server usage store requirements (ROT-011 to ROT-013).
- 2026-12-12: The limit became optional (ROT-010, new ROT-014), at the owner's request: an SMTP server's own limit is not known in advance, so mailgate relies on its limit reply. The window then only says how long to skip the provider after that reply.
- 2026-12-12: ROT-008: an empty list is allowed (no provider, no reset time), because providers are now set up after mailgate starts (provider-setup.md).
- 2026-12-12: ROT-015 and ROT-016 added at the owner's request: sites may send from their own domains, so a provider is only chosen for the domains it has verified.
