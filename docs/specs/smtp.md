# Spec: SMTP provider adapter

Status: Deprecated
ID prefix: SMT
Owner area: none (removed 2026-12-13)

## Purpose

**Removed on 2026-12-13, at the owner's request** (one SMTP server per mailgate could not serve several domains, it gives no delivery reports, and the API providers cover both sites). The adapter, its MailKit session and their tests were deleted; this spec is kept so its requirement IDs are not reused.

Sends one queued message through any SMTP server the owner already has (a mailbox at the domain's mail host, a company mail server, or an
SMTP relay service), and translates the server's answer into the outcomes the dispatcher understands (see queue.md): sent, quota exhausted, temporary
failure, permanent failure. When the server is the domain's own mail host, its existing SPF and DKIM records already cover it, so no new DNS records are needed.

## Requirements

- **SMT-001** ~~The adapter MUST connect to the configured host and port with TLS, either from the start (`SSL/TLS`, usually port 465) or by STARTTLS (`STARTTLS`, usually port 587). It MUST NOT send over an unencrypted connection, and the server's certificate MUST be validated.~~ (removed 2026-12-13) — tests: manual
- **SMT-002** ~~It MUST authenticate with the configured user name and password before sending.~~ (removed 2026-12-13) — tests: manual
- **SMT-003** ~~The message MUST have the From address with the site's display name, the single recipient, a Reply-To only when one is set, the subject, and the bodies: text only, HTML only, or both as `multipart/alternative`.~~ (removed 2026-12-13) — tests: manual
- **SMT-004** ~~A message the server accepts MUST be reported as sent, with the message's `Message-Id` as the provider message id.~~ (removed 2026-12-13) — tests: manual
- **SMT-005** ~~A temporary (4xx) reply whose text speaks of a limit, quota, rate or too many messages MUST be reported as quota exhausted, so rotation moves on. Any other 4xx reply MUST be reported as a temporary failure.~~ (removed 2026-12-13) — tests: manual
- **SMT-006** ~~A failed authentication MUST be reported as a temporary failure saying the account needs attention, so messages wait instead of being lost.~~ (removed 2026-12-13) — tests: manual
- **SMT-007** ~~A permanent (5xx) reply to the sender, the recipient or the message MUST be reported as a permanent failure naming the reply code.~~ (removed 2026-12-13) — tests: manual
- **SMT-008** ~~A connection error, a TLS failure, a protocol error and a timeout (30 seconds) MUST be reported as temporary failures. A cancellation the caller asked for MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **SMT-009** ~~Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body, the user name or the password.~~ (removed 2026-12-13) — tests: manual
- **SMT-010** ~~The adapter MUST refuse to be built without a plain host name, a port from 1 to 65535, a security choice of `SSL/TLS` or `STARTTLS`, a user name and a password; the Providers page MUST name the field (provider-setup.md).~~ (removed 2026-12-13) — tests: manual
- **SMT-011** ~~Each send MUST use its own connection, closed afterwards (with QUIT) whatever the outcome.~~ (removed 2026-12-13) — tests: manual
- **SMT-012** ~~SMTP has no webhooks: the provider MUST have no webhook endpoint and the page MUST NOT ask for a webhook secret.~~ (removed 2026-12-13) — tests: manual
- **SMT-013** ~~The key check (PRV-021) MUST connect with the chosen encryption, sign in and disconnect, sending nothing: a refused sign-in means the password or user name is refused (field `Password`); a server that cannot be reached or a TLS failure means the check could not be made.~~ (removed 2026-12-13) — tests: manual

## Behaviour and edge cases

- The adapter name is `smtp`, shown as "SMTP server". It is added on the admin interface's Providers page. One SMTP server can be set up (one account per provider type).
- It is generic: nothing in the adapter depends on one company. The owner enters the server's host, port, encryption, user name and password
  as that server documents them. Port 465 normally means `SSL/TLS`, port 587 `STARTTLS`.
- **No limit by default.** Servers allow very different amounts, so the form starts with no limit (provider-rotation.md ROT-014). mailgate
  keeps sending through the server until it answers with a limit reply (SMT-005), then skips it until the window ends. The owner can still set
  a limit when the server documents one.
- Example (not a special case in the code): IONOS documents `smtp.ionos.com`, port 465 (SSL/TLS) or 587 (STARTTLS), the mailbox address as
  user name, and an hourly limit per mailbox that it reports with `450 Mail send limit exceeded`
  (https://www.ionos.com/help/email/general-topics/ionos-mail-server-details-for-imap-pop3-and-smtp/,
  https://www.ionos.com/help/email/general-topics/what-restrictions-apply-to-sending-bulk-emails/). With a Daily window such a reply skips
  the server until 00:00 UTC (the owner chose not to add an hourly window, 2026-12-12).
- Each site's From address must be one the account may send as, usually the mailbox's own address or one of its aliases.
- A recipient refused at `RCPT TO` with 5xx fails the message (SMT-007). An address that bounces later is reported by a bounce email to the
  mailbox, which mailgate does not read, so SMTP bounces do not reach the suppression list.
- Messages are built by MimeKit, which encodes non-ASCII headers and bodies and folds long lines; header values cannot carry line breaks.

## Security and privacy notes

The password is stored encrypted with the other provider values (provider-setup.md) and sent only after TLS is established (SMT-001), to the
configured server. Certificate validation is never switched off. The server's reply text is shortened and stripped of the recipient,
Reply-To, subject, bodies, user name and password before it is stored as a message's error (SMT-009).

## Configuration

Nothing in configuration. On the Providers page the owner enters the host, port, security (`SSL/TLS` or `STARTTLS`), user name and password,
and optionally a limit (empty by default: no limit) and the window that says how long to skip the server after a limit reply.

## Verification

`SmtpProviderTests` drive the adapter through a fake SMTP session that records what it was asked and throws MailKit's own exception types.
`ProviderAdaptersTests` build it from the page's fields. The MailKit session itself (connect, TLS, authenticate, send) is checked by hand
against the owner's real server once credentials are entered: send one message from a site and see it arrive.

## Known limitations

- No delivery reports or bounce tracking (SMT-012, Behaviour).
- No hourly quota window (see Behaviour).
- The reply text that means "limit reached" differs between servers; mailgate recognises the words limit, quota, rate and "too many" in a 4xx reply. A server that says it differently gets a temporary failure and a retry instead of rotation.
- A new connection per message: fine for a few sites, slower than pooling for large volumes.
- A mailbox server usually lets the account send only as its own address or its aliases. When sites send from their own
  addresses (sites.md SIT-010), list on the provider only the domains that mailbox may send as (provider-setup.md PRV-017).
- The library is MailKit 5.1.0 (MIT, .NET Foundation; the replacement Microsoft's documentation names for `System.Net.Mail.SmtpClient`), confirmed by the owner on 2026-12-12. It brings MimeKit.Core 5.1.0 (MIT).

## Change log

- 2026-12-13: SMT-013: sign-in check on save (PRV-021).
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): SMT-010 no longer asks for one; the From address is the message's (PRV-018).
- 2026-12-12: Messages may carry their site's own From address (provider-setup.md PRV-018), also used for the Message-ID domain; noted the mailbox's own sending rules. No SMT requirement changed.
- 2026-12-12: Made generic at the owner's request: the page's hints and the spec no longer assume IONOS, and the server starts with no limit (provider-rotation.md ROT-014). No requirement changed.
- 2026-12-12: New spec and adapter (SMT-001 to SMT-012), at the owner's request, so an existing mailbox such as IONOS can send for mailgate.
- 2026-12-13: Removed at the owner's request; every requirement struck through, the adapter and its tests deleted (provider-setup.md PRV-019).
