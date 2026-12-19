# Spec: Emailit provider adapter

Status: Implemented
ID prefix: EIT
Owner area: src/Mailgate.Infrastructure/Providers/Emailit; src/Mailgate.Infrastructure/Providers/ProviderAdapters.cs (registration)

## Purpose

Sends one queued message through Emailit's email API (v2) and translates its answer into the outcomes the dispatcher understands (see
queue.md). Emailit's free tier ("Pay as you go" before a first purchase) sends 3,000 emails a month, at most 100 a day, for up to 3
sending domains, with no card on file, and includes signed webhooks (webhooks.md HOK-130 to HOK-133) and a domains API (domains.md).

## Requirements

- **EIT-001** The adapter MUST POST to `https://api.emailit.com/v2/emails` with `Authorization: Bearer <API key>` and a JSON body with `from` (`Name <address>`, the site's display name and its From address), `to` (the To addresses), `subject`, `html` and `text` (each only when not empty), `reply_to` only when set, and `tracking` false, so Emailit rewrites no links and adds no tracking pixel. — tests: EmailitProviderTests
- **EIT-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left `from` MUST be the bare address. — tests: EmailitProviderTests
- **EIT-003** A 2xx answer MUST be reported as sent, with `id` as the provider message id and each entry of `ids` (address to id) kept with its recipient (delivery.md DLV-009). — tests: EmailitProviderTests
- **EIT-004** HTTP 402 (no credits left), and HTTP 429 whose `error` or `message` names the daily limit, a quota or credits, MUST be reported as quota exhausted. — tests: EmailitProviderTests
- **EIT-005** Any other HTTP 429 (Emailit's limit of 2 messages a second) MUST be reported as a temporary failure. — tests: EmailitProviderTests
- **EIT-006** HTTP 401 and 403 (key, scope, suspended or not yet verified workspace) and HTTP 422 whose `error` is "Domain not verified" MUST be reported as a temporary failure saying the key, account or sender needs attention. — tests: EmailitProviderTests
- **EIT-007** Other 4xx answers MUST be reported as a permanent failure naming the status and Emailit's `error` and `message`. — tests: EmailitProviderTests
- **EIT-008** HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: EmailitProviderTests
- **EIT-009** Failure details MUST NOT contain a recipient, the Reply-To address, the subject, a body, a file name or the API key. — tests: EmailitProviderTests
- **EIT-010** The adapter MUST refuse to be built without an API key, naming the setting. A message without a From address MUST fail permanently without calling Emailit (provider-setup.md PRV-018). — tests: EmailitProviderTests
- **EIT-011** Adding `emailit` on the Providers page MUST ask for the API key and an optional domain setup key (provider-setup.md PRV-020), MUST be refused while the API key is missing, and its suggested limit MUST be 100 a day. — tests: ProviderAdaptersTests, ProviderAdminTests
- **EIT-012** Domain setup (domains.md) MUST use the optional domain setup key (a key with Full Access); without it the provider shows "No domain setup key". A domain MUST be read with `GET /v2/domains/{domain}` (404 means not added), added with `POST /v2/domains` `{"name"}` (409, or an answer saying it exists, MUST read it instead) and checked with `POST /v2/domains/{domain}/verify`. The records MUST be the `dns_records` entries marked `required` (type, full `name`, `value`, `priority`); the domain is verified when `verification_status` is `verified`, waits while it is anything else, and is reported as a failure naming `denial_reason` when it is `denied`. — tests: EmailitDomainSetupTests, ProviderAdaptersTests
- **EIT-013** In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure with Emailit's `message` (else its `error`), never containing a key; cancellation by the caller MUST propagate. — tests: EmailitDomainSetupTests
- **EIT-014** The key check (PRV-021) MUST be `GET /v2/domains?limit=1`: for the API key, 2xx or 403 (a Sending-scope key, which may only send) means it works and 401 means it is refused (field `ApiKey`); for the domain setup key, only 2xx means it works, 401 refuses it and 403 MUST refuse it saying it needs Full Access (field `DomainKey`). — tests: ProviderKeyCheckTests
- **EIT-015** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (arrays of addresses, `cc` and `bcc` only when not empty), and every file in `attachments` as `{"filename", "content": <base64>, "content_type"}`. — tests: EmailitProviderTests

## Behaviour and edge cases

- The adapter name is `emailit`. It is added on the admin interface's Providers page.
- Free tier (checked 2026-12-19 in the account, Billing and Get started, and at https://emailit.com/pricing/): 3,000 credits a month,
  100 emails a day, 3 sending domains, no payment method on file, auto-refill off. One recipient (To, CC or BCC) costs one credit, and
  mailgate counts recipients the same way (provider-rotation.md ROT-017). The 100 a day is the limit that matters, so mailgate counts
  that; the monthly credits are found by Emailit's 402 answer (EIT-004).
- A new workspace starts in sandbox mode: it can mail only its own team members (other recipients get 403
  `unverified_workspace_recipient`, EIT-006) until Emailit approves a production-access request, which can be made only once one
  sending domain is verified. Until then the provider should list no sending domain (PRV-017), so rotation never hands it mail.
- Emailit sends one email per recipient, each with its own id (`em_…`); the answer's `id` is the first recipient's.
- Emailit's records for a domain sit on their own names (`emailit.<domain>` MX and SPF TXT, `emailit._domainkey.<domain>` DKIM), so
  the domain's own SPF record is not changed. The DMARC, link-tracking and inbound records are not required and are not asked for.
- A 401, 403 or unverified domain is temporary on purpose: the owner can fix the key, the workspace or the domain.
- A sending key answers 403 "Permission denied: full" on the domains API; that proves the key is real (EIT-014).

## Security and privacy notes

The API key is sent only in a request header to Emailit's HTTPS endpoint. It is stored encrypted (provider-setup.md) and is never
logged or stored in a message error. Error texts are cleaned of the recipients, Reply-To, subject, bodies, file names and key, and
shortened. Tracking is switched off per message (EIT-001).

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner enters the API key (Emailit: API Keys, Sending scope is
enough), optionally the domain setup key (a Full Access key, for the Domains page), the limit and window (suggested: 100 a day), the
sending domains if wanted (PRV-017), and the webhook secret (webhooks.md).

## Verification

Unit tests drive the adapter through a fake HTTP handler; no test calls Emailit. The webhook signature is tested against the test
vector Emailit publishes. A real send is a manual check once a domain is verified and production access is granted.

## Known limitations

- Emailit's answer when the 100-a-day limit of the free tier is reached is documented only for the paid 5,000 limit (HTTP 429, error
  "Daily limit exceeded"); EIT-004 assumes the free tier answers the same way.
- Emailit's `email.bounced` event does not say whether a bounce is permanent, and it also covers retries that ran out after 72 hours
  and emails Emailit could not send at all; mailgate treats every one as a hard bounce (HOK-132).
- The `Idempotency-Key` header is not used yet.

## Change log

- 2026-12-19: Initial spec and implementation (EIT-001 to EIT-015), at the owner's request: free tier with 3 sending domains, no card,
  no branding (provider-setup.md PRV-019). The owner's account exists; no sending domain yet.
