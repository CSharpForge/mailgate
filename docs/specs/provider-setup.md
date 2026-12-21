# Spec: Provider setup in the admin interface

Status: Implemented
ID prefix: PRV
Owner area: src/Mailgate.Core/Providers (roster, admin rules, adapter description); src/Mailgate.Infrastructure/Providers (adapters, SQL store), src/Mailgate.Infrastructure/Secrets (encryption); src/Mailgate.Api (wiring, admin pages)

## Purpose

Mailgate used to need its providers before it could start: their order and quotas in `config/mailgate.json`, their API keys, webhook
secrets and the shared From address in `.env`. The owner wants to deploy mailgate first and set providers up afterwards, from the admin
interface, without editing files or restarting. This spec moves the From address and every provider (which ones, their order, quota,
credentials and webhook secret) into the database, managed on the admin interface's Providers page. Mailgate starts and accepts mail with
no provider at all, and holds that mail in the queue until one is added.

## Requirements

### Where providers live

- **PRV-001** The providers (which ones, their order, limit and window, credentials and webhook secret) MUST be stored in the database and changed only in the admin interface. Configuration (`Mailgate:Rotation`, `Mailgate:Sender`, `Mailgate:Webhooks` and the per-provider sections such as `Mailgate:Brevo`) MUST NOT supply them; when any of those settings is present, start-up MUST log one warning naming each section and saying it is ignored. — tests: ApiStartupTests
- **PRV-002** Mailgate MUST start with no provider. The site API MUST then accept and queue messages as usual (202), and start-up MUST log a warning that nothing is sent until a provider is set up. — tests: ApiStartupTests
- **PRV-003** While no provider is set up, the worker MUST NOT send or fail a queued message: it MUST put it back in the queue, due one minute later, without counting an attempt, with the note "Waiting for a provider to be set up in the admin interface.". Once a provider is added, waiting messages MUST be sent at their next turn without a restart. — tests: MessageDispatcherTests, ProviderSetupEndToEndTests

### The Providers page

- **PRV-004** ~~The Providers page MUST let the owner set the From address: one plain address by the rules API-004 applies to `to`. It is used for every site without a From address of its own (sites.md SIT-010) from the next send, and the change MUST be recorded in the audit log (`sender.changed`, target the new address).~~ (removed 2026-12-13: there is no shared From address; every site sends from its own, sites.md SIT-010) — tests: manual
- **PRV-005** Adding a provider MUST offer only provider types that have an adapter and are not added yet, and MUST ask for that adapter's credential fields, an optional limit (empty for no limit, ROT-014, or a whole number from 1 to 10,000,000), a window (`Hourly`, `Daily` or `Monthly`) and, when the adapter has webhooks, an optional webhook secret. The form MUST be pre-filled with the free quota documented in that adapter's spec, or with no limit when the adapter documents none. The new provider MUST go last in the order. — tests: ProviderAdminTests, AdminProvidersTests
- **PRV-006** Every field MUST be checked on the server: required fields not empty (an optional field may be left empty, PRV-020), at most 1000 characters, no control characters, a choice field one of its choices (no current adapter has one), and the values MUST be accepted by the adapter itself (for example a Resend signing secret must be a `whsec_` key). A refused form MUST change nothing, MUST name the field, MUST keep what was typed except secrets, and MUST make no audit entry. — tests: ProviderAdminTests, ProviderAdaptersTests, AdminProvidersTests
- **PRV-007** Editing a provider MUST let the owner change its limit, window, non-secret fields, secret fields and webhook secret. A secret field or webhook secret left empty MUST keep the stored value; a ticked "remove the webhook secret" MUST remove it. — tests: ProviderAdminTests, AdminProvidersTests
- **PRV-008** The owner MUST be able to move a provider up or down; rotation MUST use the new order from the next send. — tests: ProviderAdminTests, AdminProvidersTests
- **PRV-009** Removing a provider MUST need a ticked confirmation naming it, and MUST delete its credentials and webhook secret. Its usage counts and the messages it sent (which keep its name) MUST be kept, and adding it again later MUST start from those counts. — tests: ProviderAdminTests, SqlProviderStoreTests, AdminProvidersTests
- **PRV-010** Every change (add, edit, move, remove) MUST take effect for the next send and the next webhook call without a restart, and MUST be recorded in the audit log (`provider.added`, `provider.updated`, `provider.moved`, `provider.removed`) with the provider name as target and the caller's address. — tests: ProviderAdminTests, AdminProvidersTests
- **PRV-011** The page MUST list the providers in order with their limit (or "No limit"), window, use in the current window, window end, out-of-quota state (as ADM-023), its sending domains (or "Any domain"), whether a webhook secret is set, and the webhook URL path. The Providers page and the Overview page MUST warn when no provider is set up. — tests: AdminProvidersTests

### Secrets

- **PRV-012** A provider's credentials (all of its fields) and its webhook secret MUST be stored only encrypted, with AES-256-GCM under the key `Mailgate:Secrets:Key`, a fresh random nonce for every value, and the provider's name as associated data, so that a value copied into another provider's row does not decrypt. — tests: SecretBoxTests, SqlProviderStoreTests
- **PRV-013** `Mailgate:Secrets:Key` MUST be exactly 64 hexadecimal characters (32 random bytes, for example from `openssl rand -hex 32`); a missing or malformed key MUST stop the start, naming the setting. — tests: SecretBoxTests, ApiStartupTests
- **PRV-014** A stored provider whose values cannot be decrypted (the key was changed, or the row was altered) MUST NOT stop mailgate. It MUST be left out of rotation and webhooks, an error naming the provider (and no value) MUST be logged, and the Providers page MUST mark it and ask for its credentials again; saving them on its edit page MUST repair it. — tests: ProviderRosterTests, AdminProvidersTests
- **PRV-015** After a secret field or webhook secret is saved, the admin interface MUST NOT show it again (the field is empty and says whether a value is set), and no secret MUST be written to a log line or an audit entry. — tests: ProviderAdminTests, AdminProvidersTests

- **PRV-017** Adding or editing a provider MUST accept an optional list of sending domains (separated by commas, spaces or line breaks; repeats dropped; at most 50; each a domain name of at least two dot-separated labels made of letters, digits and inner hyphens, each label at most 63 characters, at most 253 characters in all), stored in lower case. Any other entry MUST be refused naming `Domains`, changing nothing. An empty list means the provider sends for no domain: it is kept, out of use, until a domain is listed (provider-rotation.md ROT-015). — tests: ProviderAdminTests, SqlProviderStoreTests, AdminProvidersTests
- **PRV-028** A sending domain MUST be listed by at most 2 providers (the owner's choice). Adding or editing a provider whose list would make a domain listed by a third MUST be refused naming `Domains`, the domain and the providers that list it, changing nothing. — tests: ProviderAdminTests, AdminProvidersTests
- **PRV-018** Every adapter MUST send from the message's From address, which is its site's (API-015, SIT-010); a message without one MUST be reported as a permanent failure saying so, without calling the provider. — tests: BrevoProviderTests, MailjetProviderTests, ResendProviderTests, AhaSendProviderTests, MailerooProviderTests, SendPulseProviderTests, EmailitProviderTests, ZeptoMailProviderTests
- **PRV-020** An adapter MAY have optional fields; Resend, AhaSend, Maileroo and Emailit have one, the domain setup key their APIs need to manage sending domains (domains.md). An optional field left empty MUST NOT be stored on adding and MUST keep the stored value on editing (as PRV-007), and the form MUST mark it optional. — tests: ProviderAdminTests, ProviderAdaptersTests, AdminProvidersTests
- **PRV-021** Adding a provider, and editing one when a credential field was typed, MUST check its keys with the provider by a read-only request when its adapter can (each adapter's spec says how) before storing anything. A key the provider refuses MUST refuse the form, naming that field, with no audit entry. When the provider cannot be reached or answers unclearly, or the adapter has no check, the provider MUST still be saved and the page MUST say that its keys were not checked. The check MUST NOT send an email or change anything at the provider, and its messages MUST NOT contain a key. — tests: ProviderAdminTests, AdminProvidersTests, ProviderKeyCheckTests
- **PRV-019** Mailgate MUST offer only provider types whose free plan lets one account send for more than one domain, and that sends without a card on file and adds no branding of its own to the messages (the owner's rules, 2026-12-19): Brevo, Mailjet, Resend, AhaSend, Maileroo, SendPulse, Emailit and ZeptoMail (whose free credit is one-time, zeptomail.md). Mailtrap, Mailgun and MailerSend, whose free plans allow one sending domain, MUST NOT be offered, nor Elastic Email (the owner's choice: its free account asks for a card before it may send, and it has no webhooks or domain API on the free plan) or SMTP2GO (the owner's choice: an unreliable platform in the owner's use) or Sweego (the owner's choice: a new account was locked out of signing in) or Postmark (the owner's choice: new accounts must wait for manual approval) or an SMTP server (the owner's choice: one per mailgate cannot serve several domains, and it gives no delivery reports). A stored provider of a type that is no longer offered MUST be left out of rotation and webhooks and named as a problem, without stopping mailgate. — tests: ProviderAdaptersTests, ProviderRosterTests

### Test send

- **PRV-022** The Providers page MUST offer a "Send test" page for each provider in rotation. It MUST ask for a site, offering only enabled sites that have a From address the provider may send for (ROT-015), and for one recipient address by the rules API-004 applies to `to`. A provider that is not in rotation (not stored, or left out as PRV-014 and PRV-019 say) MUST answer 404. — tests: ProviderTesterTests, AdminProviderTestTests
- **PRV-023** Sending a test MUST send one message straight through that provider's adapter, whatever its place in the order and whatever rotation thinks of its quota, from the site's From name and From address, with the subject "mailgate test through <provider display name>" and a fixed text body naming the provider, the site and the time, and nothing else. A recipient on the suppression list, a site that is not offered, or an address that is not valid MUST be refused naming the field, sending nothing and recording nothing. — tests: ProviderTesterTests, AdminProviderTestTests
- **PRV-024** A test the provider accepts MUST count as one send in that provider's current window, and a quota answer MUST be reported to rotation as for any message (QUE-003). A test MUST NOT raise an alert. — tests: ProviderTesterTests
- **PRV-025** Every test that was sent MUST be stored as a finished message of its site, marked as a test: Sent with the provider and the provider's message id, or Failed with the provider and its answer. A provider's delivery reports MUST attach to it as to any other message (delivery.md). The message log MUST tag it "test" and MUST let the owner show only tests or hide them (ADM-020). — tests: ProviderTesterTests, SqlMessageStoreTests, AdminProviderTestTests, AdminMessagesTests
- **PRV-026** At most one test per provider per minute MUST be sent; a test asked for sooner MUST be refused saying to wait, sending nothing. Every test that was sent MUST be recorded in the audit log as `provider.test`, with "<provider>: <site>" as target and the caller's address, and never the recipient. — tests: ProviderTesterTests, AdminProviderTestTests
- **PRV-027** After a test the page MUST show what happened: accepted, with the provider's message id and a link to the message in the message log, or the provider's answer. — tests: AdminProviderTestTests

### Webhooks

- **PRV-016** `POST /webhooks/{name}` MUST be answered by the receiver of a stored, readable provider of that name whose adapter has webhooks and which has a webhook secret; for any other name it MUST answer 404 (HOK-001). — tests: ProviderRosterTests, WebhookApiTests

## Behaviour and edge cases

- **Provider types.** Each adapter (Brevo, Mailjet, Resend, AhaSend and Maileroo) describes itself: its name, its fields (label, secret or not, choices), whether it has webhooks, and its documented free quota. The page is built from that description, so a new adapter needs no change to the page, the store or rotation.
- **One account per provider type.** A provider's name is its type (`brevo`, `resend`, ...). Usage counts are kept by name, so removing a provider and adding it again continues its counts.
- **Fields per type:** Brevo: API key. Mailjet: API key, secret key. Resend: API key, optional full-access key for domain setup. AhaSend: account ID, API key, optional domain setup key. Maileroo: sending key, optional account API key for domain setup. Secret fields are typed into password inputs.
- **No provider yet.** Messages are accepted and stay `Queued`. Every minute the worker looks again; nothing is counted against the retry limit, so a message can wait as long as it takes the owner to add a provider.
- **One From address per site.** There is no shared From address: every site sends from its own (SIT-010) through any provider allowed to
  send for its domain. Each domain has to be verified (SPF and DKIM records) at each provider that
  sends for it. Each domain is sent for by at most 2 providers (PRV-028): list it on the two chosen providers once they have verified
  it, so rotation never hands mail to a provider that would refuse it (PRV-017, ROT-015). A provider with no domain listed is idle.
- **Unreadable secrets.** If `Mailgate:Secrets:Key` is lost or changed, stored providers cannot be decrypted. Mailgate keeps running (without them), and the owner re-enters each provider's credentials on its edit page. The webhook secret of such a provider is gone too and must be entered again.
- **Mail in flight.** Removing or changing a provider never touches messages that were already sent; they keep the provider's name and its webhooks still find them while a receiver exists for that name.

## Security and privacy notes

- The database holds provider API keys, so they are encrypted with a key that is not in the database: a database backup or a SQL login alone reveals none of them. The key lives in `.env` (`MAILGATE_SECRETS_KEY`) and in memory.
- The associated data (the provider name) stops a row's ciphertext from being reused under another provider's name.
- Secrets are never shown back, logged or audited. Values typed into a refused form are not echoed back for secret fields.
- Every page is behind the owner's sign-in, the network check and CSRF protection (admin.md).
- Losing the key loses only the provider credentials (they are re-entered); nothing else in the database depends on it.

## Configuration

- `Mailgate:Secrets:Key` (required): 64 hex characters. In Docker, `MAILGATE_SECRETS_KEY` in `.env`. Back it up with the database backups' notes; without it the stored credentials must be entered again.
- Everything else on this page is data in the database, not configuration.

## Verification

Core rules (`ProviderAdminTests`, `ProviderRosterTests`) use in-memory stores and fake adapters. `SecretBoxTests` check the encryption. `SqlProviderStoreTests` run against a real SQL Server container. `ProviderAdaptersTests` build every real adapter from its fields. `AdminProvidersTests` and `ProviderSetupEndToEndTests` go through the real HTTP pipeline with a real database.

## Known limitations

- One account per provider type (two Brevo accounts would need two names, which the adapters do not support).
- Keys are checked with the provider on save where it documents a read-only request (PRV-021); Maileroo's sending key cannot be, so for it a test send (PRV-022) shows whether the key works.
- No key rotation for `Mailgate:Secrets:Key`: changing it means re-entering every provider's credentials.
- Moving a provider is one step at a time (up or down).

## Change log

- 2026-12-21: Added ZeptoMail (zeptomail.md) to PRV-018 and PRV-019, at the owner's request.
- 2026-12-19: Added Emailit (emailit.md) to PRV-018, PRV-019 and PRV-020, at the owner's request.
- 2026-12-19: At the owner's request: an empty list of sending domains now means no domain (the provider is kept, out of use; PRV-017), and new PRV-028 allows at most 2 providers per sending domain.
- 2026-12-19: Added SendPulse (sendpulse.md) to PRV-018 and PRV-019; PRV-019 also states the owner's rules of no card and no branding. PRV-005: the window may be `Hourly` (provider-rotation.md ROT-020).
- 2026-12-18: New PRV-022 to PRV-027, at the owner's request: a test send per provider from the Providers page, stored as a test message.
- 2026-12-13: The SMTP server provider type is removed at the owner's request (smtp.md deprecated); PRV-019 no longer offers it, PRV-005 and PRV-006 no longer name it.
- 2026-12-13: Postmark removed at the owner's request (PRV-018, PRV-019, PRV-020 updated; postmark.md is deprecated).
- 2026-12-13: Sweego removed at the owner's request (PRV-018, PRV-019 updated; sweego.md is deprecated).
- 2026-12-13: New PRV-021, at the owner's request: keys are checked with the provider when a provider is saved.
- 2026-12-13: At the owner's request there is no shared From address: PRV-004 removed; PRV-001, PRV-002, PRV-005, PRV-010, PRV-011 and PRV-018 reworded. Every site has its own From address (sites.md SIT-010).
- 2026-12-13: SMTP2GO removed at the owner's request (PRV-018 and PRV-019 updated; smtp2go.md is deprecated).
- 2026-12-13: Elastic Email removed at the owner's request (PRV-019 and PRV-018 updated; elasticemail.md is deprecated).
- 2026-12-13: Optional fields for the domain setup keys of Resend, Postmark, AhaSend and Maileroo (new PRV-020, PRV-006 reworded), for the Domains page (domains.md).
- 2026-12-13: Added AhaSend, Maileroo and Postmark (ahasend.md, maileroo.md, postmark.md) to PRV-018 and PRV-019.
- 2026-12-13: Added Sweego (sweego.md) to PRV-018 and PRV-019.
- 2026-12-13: At the owner's request mailgate offers only providers whose free plan allows more than one sending domain: new PRV-019; Mailtrap, Mailgun and MailerSend removed (their specs are deprecated); PRV-006's choice-field example is now the SMTP encryption; PRV-018 no longer cites the removed adapters' tests.
- 2026-12-12: Per-site From addresses, at the owner's request: PRV-004 reworded (the shared From address is the default for sites without one), PRV-011 shows sending domains, new PRV-017 (sending domains per provider) and PRV-018 (adapters send from the message's own From address).
- 2026-12-12: The limit is optional (PRV-005, PRV-011): empty means no limit (provider-rotation.md ROT-014). The SMTP server starts with no limit.
- 2026-12-12: The SMTP adapter (smtp.md) is a new provider type; nothing here changed.
- 2026-12-12: New spec, at the owner's request: providers and the From address move from configuration into the database and are set up in the admin interface (PRV-001 to PRV-016). Mailgate now starts without providers and holds mail until one is added.
