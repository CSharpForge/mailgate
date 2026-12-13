# Spec: Postmark provider adapter

Status: Deprecated
ID prefix: PMK
Owner area: none (removed 2026-12-13)

## Purpose

**Removed on 2026-12-13, at the owner's request** (new Postmark accounts must wait for manual approval and may only send within their own domain until then). The adapter, its webhook receiver, its domain setup and their tests were deleted; this spec is kept so its requirement IDs are never reused. Everything below describes the removed adapter.

Sends one queued message through Postmark's email API and translates its answer into the outcomes the dispatcher understands (see queue.md). Postmark's free Developer plan sends 100 emails a month for up to 10 domains and includes event webhooks (webhooks.md HOK-120 to HOK-123).

## Requirements

- **PMK-001** ~~The adapter MUST POST to `https://api.postmarkapp.com/email` with the header `X-Postmark-Server-Token: <token>`, `Accept: application/json` and a JSON body with `From` (the site's display name and the sender address), `To`, `Subject`, `HtmlBody` and `TextBody` (each only when not empty), `ReplyTo` only when set, `MessageStream` `outbound`, `TrackOpens` false and `TrackLinks` `None`.~~ (removed 2026-12-13) — tests: manual
- **PMK-002** ~~A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left the bare address MUST be used.~~ (removed 2026-12-13) — tests: manual
- **PMK-003** ~~A 2xx answer with `ErrorCode` 0 MUST be reported as sent with `MessageID` as the provider message id.~~ (removed 2026-12-13) — tests: manual
- **PMK-004** ~~HTTP 402, `ErrorCode` 405 (not allowed to send, out of credits), and an error `Message` that names a quota, a credit, or a sending limit that is reached or exceeded, MUST be reported as quota exhausted.~~ (removed 2026-12-13) — tests: manual
- **PMK-005** ~~`ErrorCode` 406 (inactive recipient) MUST be reported as a permanent failure.~~ (removed 2026-12-13) — tests: manual
- **PMK-006** ~~HTTP 401 and `ErrorCode` 10 (token), 400 and 401 (sender signature), 412 and 413 (account approval), 1235, 1236 and 1454 (message stream) and 1480 (IP allow list) MUST be reported as a temporary failure saying the key or account needs attention.~~ (removed 2026-12-13) — tests: manual
- **PMK-007** ~~Other errors MUST be reported as a permanent failure naming the `ErrorCode` and Postmark's `Message`.~~ (removed 2026-12-13) — tests: manual
- **PMK-008** ~~HTTP 429, 408, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **PMK-009** ~~Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the server token.~~ (removed 2026-12-13) — tests: manual
- **PMK-010** ~~The adapter MUST refuse to be built without a server token, naming the setting.~~ (removed 2026-12-13) — tests: manual
- **PMK-011** ~~Adding `postmark` on the Providers page MUST be refused while its server token is missing, and its suggested limit MUST be 100 a month.~~ (removed 2026-12-13) — tests: manual
- **PMK-012** ~~Domain setup (domains.md) MUST use the optional account API token (`X-Postmark-Account-Token`, provider-setup.md PRV-020); without it the provider shows "No domain setup key". A domain MUST be found in `GET /domains?count=500&offset=0` by `Name`, read with `GET /domains/{id}`, added with `POST /domains` `{"Name","ReturnPathDomain":"pm-bounces.<domain>"}` (`ErrorCode` 512, already exists, MUST find it instead) and checked with `PUT /domains/{id}/verifyDkim` and `PUT /domains/{id}/verifyReturnPath`. The records MUST be the DKIM TXT (`DKIMPendingHost`/`DKIMPendingTextValue` when set, else `DKIMHost`/`DKIMTextValue`) and the return-path CNAME (`ReturnPathDomain` to `ReturnPathDomainCNAMEValue`); the domain is verified when `DKIMVerified` and `ReturnPathDomainVerified` are true.~~ (removed 2026-12-13) — tests: manual
- **PMK-013** ~~In domain setup, HTTP 401 or 403 MUST be reported as "the key was refused or may not manage domains", any other error, a timeout or an unreadable answer as a failure naming Postmark's `ErrorCode` and `Message`, never containing a token; cancellation by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **PMK-014** ~~The key check (PRV-021) MUST be `GET /server` with the server token and, when the domain setup key is given, `GET /servers?count=1&offset=0` with it as the account token: 200 means it works; 401 means it is refused (fields `ServerToken`, `DomainKey`).~~ (removed 2026-12-13) — tests: manual

## Behaviour and edge cases

- The adapter name is `postmark`. It is added on the admin interface's Providers page.
- Free plan: 100 emails a month, no overages, up to 10 custom sending domains, event webhooks (https://postmarkapp.com/pricing, checked in the rendered table on 2026-12-13).
- New Postmark accounts are pending approval at first; until approved, recipients must share the From domain (`ErrorCode` 412), which PMK-006 treats as the owner's to fix.
- Tracking is switched off per message (`TrackOpens` false, `TrackLinks` `None`).

## Security and privacy notes

The credential is sent only in a request header to Postmark's HTTPS endpoint. It is stored encrypted (provider-setup.md) and is never
logged or stored in a message error. Error texts are cleaned of the recipient, Reply-To, subject, bodies and credential, and shortened.

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner enters the server API token, the limit and window (suggested: 100 a month),
the sending domains if wanted (PRV-017), and the webhook secret (webhooks.md).

## Verification

Nothing to verify: the adapter was removed on 2026-12-13. `ProviderAdaptersTests` checks that it is no longer offered (PRV-019).

## Known limitations

- Postmark documents no error code for a used-up free allowance other than 405 (not allowed to send); PMK-004 also matches the wording.
- The free allowance is small (100 a month), so Postmark is mainly a spare.

## Change log

- 2026-12-13: Removed at the owner's request (provider-setup.md PRV-019). Every PMK requirement is struck through.
- 2026-12-13: PMK-014: key check on save (PRV-021).
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): PMK-010, PMK-011 no longer mention it; the adapter sends from the message's From address (PRV-018).
- 2026-12-13: Domain setup from the Domains page (domains.md): PMK-012, PMK-013.
- 2026-12-13: Initial spec and implementation (PMK-001 to PMK-011), at the owner's request (free plan with more than one sending domain, provider-setup.md PRV-019).
