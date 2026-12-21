# Design (draft)

## Goal

One service that all of a person's sites call to send email, so providers, templates and bounce handling live in one place. It runs entirely on free provider tiers by rotating between providers as each one's free quota runs out.

## Request flow

1. A site calls `POST /v1/emails` with `X-Api-Key`.
2. The gateway checks the key, the site's rate limit and the suppression list.
3. The message is stored and queued.
4. A background worker asks the provider selector for a provider with budget left and sends through that adapter. It retries with backoff.
5. Providers report delivered, bounced or spam events to webhooks. The gateway updates the message status and the shared suppression list.

## Provider rotation

Providers: Brevo, Mailjet, Resend, AhaSend, Maileroo, SendPulse, Emailit and ZeptoMail; only providers whose free plan can send for more than one domain (Mailtrap, Mailgun and MailerSend were removed for allowing one; SMTP servers were removed at the owner's request). One account per provider; no extra accounts to multiply a quota.

- Ordered priority list. Each provider has a quota policy: limit, window (daily or monthly) and reset time and time zone.
- The gateway counts sends per provider per window. It uses the first provider in priority order that still has budget.
- A quota or rate-limit error (HTTP 429 or the provider's equivalent) or an outage marks the provider as exhausted until its window resets, and the message moves to the next provider. A wrong local count therefore cannot block mail.
- Daily providers return to service when their window resets. The first provider takes over again after its reset.
- If every provider is exhausted, messages stay queued and send after the next reset. Nothing is dropped silently.
- Every message records which provider sent it.
- Provider quotas are configuration, not code, and must be verified against each vendor's own pricing page when the adapter is written.

## Sender identity

Each site sends from its own From address (there is no shared one), on a domain verified at every provider with DKIM (and SPF where the provider asks for it). DMARC passes through DKIM alignment, and SPF is kept light to stay under the 10-lookup limit. Each site gets its own display name and Reply-To. The admin Domains page adds a domain at every provider whose API allows it, shows the DNS records they need, adds them to the domain's Cloudflare zone after the owner confirms (never deleting or replacing a record other than extending SPF), and lists a provider as able to send for the domain once it reports it verified (docs/specs/domains.md). The domains are data and are never committed.

## Core pieces

- `IEmailProvider`: send a message, parse that provider's webhook events, report its quota policy.
- `ProviderSelector`: picks the provider for a send from the priority list, counts and quota windows.
- Per-site config: hashed API key, display name, Reply-To, rate limit, allowed templates.
- Suppression list: hard bounces, spam complaints, unsubscribes and provider blocks. Shared across providers.

## Open questions

- Brevo: whether a send requires the recipient to be a Brevo contact.
- Each provider: exact free quotas, reset time and domain limits, taken from the vendor's own page.
- Final stack choice.

Specs for each feature go in `docs/specs/` and are kept in sync with the code.
