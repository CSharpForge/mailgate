# Spec: Sweego provider adapter

Status: Deprecated
ID prefix: SWG
Owner area: none (removed 2026-12-13)

## Purpose

**Removed on 2026-12-13, at the owner's request** (the new account was locked out of signing in). The adapter, its webhook receiver and their tests were deleted; this spec is kept so its requirement IDs are never reused. Everything below describes the removed adapter.

Sends one queued message through Sweego's email API (`POST https://api.sweego.io/send`) and translates Sweego's answer into
the outcomes the dispatcher understands (see queue.md). Sweego's free plan sends 100 emails a day for any number of domains and
includes a signed webhook, so bounces and complaints are tracked (webhooks.md HOK-090 to HOK-093).

## Requirements

- **SWG-001** ~~The adapter MUST POST to `https://api.sweego.io/send` with the header `Api-Key: <key>` and a JSON body with `channel` `email`, `provider` `sweego`, `recipients` (the single recipient as `{"email": …}`), `from` (`email` the sender address, `name` the site's display name), `subject`, `message-html` and `message-txt` (each only when not empty), `reply-to` (`{"email": …}`) only when set, and `tracking_open` false.~~ (removed 2026-12-13) — tests: manual
- **SWG-002** ~~A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left the `name` field MUST be left out.~~ (removed 2026-12-13) — tests: manual
- **SWG-003** ~~Any 2xx answer MUST be reported as sent.~~ (removed 2026-12-13) — tests: manual
- **SWG-004** ~~On success the provider message id MUST be the recipient's entry in `swg_uids` (address compared ignoring case), else the first id found in `swg_uids` (an object's values or an array's items), else `transaction_id`, else none.~~ (removed 2026-12-13) — tests: manual
- **SWG-005** ~~HTTP 402, and any 4xx answer whose error text names a quota, a credit, or a sending limit that is reached or exceeded (not, for example, "limited to 5 headers"), MUST be reported as quota exhausted.~~ (removed 2026-12-13) — tests: manual
- **SWG-006** ~~Any other HTTP 429 MUST be reported as a temporary failure, not as quota exhausted.~~ (removed 2026-12-13) — tests: manual
- **SWG-007** ~~HTTP 401 and 403 MUST be reported as a temporary failure saying the key or account needs attention.~~ (removed 2026-12-13) — tests: manual
- **SWG-008** ~~Other 4xx answers (except 408, 409 and 429) MUST be reported as a permanent failure naming the HTTP status and Sweego's error text (`detail` as text, or the `msg` of each entry of a `detail` list, else `message`).~~ (removed 2026-12-13) — tests: manual
- **SWG-009** ~~HTTP 408, 409, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate.~~ (removed 2026-12-13) — tests: manual
- **SWG-010** ~~Failure details MUST NOT contain the recipient, the Reply-To address, the subject, a body or the API key, and MUST be shortened.~~ (removed 2026-12-13) — tests: manual
- **SWG-011** ~~The adapter MUST refuse to be built without an API key, naming the missing setting.~~ (removed 2026-12-13) — tests: manual
- **SWG-012** ~~Adding `sweego` on the Providers page MUST be refused while its API key is missing, naming the field, and MUST succeed when all are present (provider-setup.md); its suggested free limit MUST be 100 a day.~~ (removed 2026-12-13) — tests: manual

## Behaviour and edge cases

- The adapter name is `sweego`. It is added on the admin interface's Providers page.
- Sweego's free plan: 100 emails a day, unlimited domains, API and SMTP, one webhook, 7 days of logs (https://www.sweego.io/pricing).
- Each sending domain must be verified in Sweego (SPF and DKIM records). The API key must be allowed to use those domains (a key
  created in Sweego's portal may use all domains by default; https://learn.sweego.io/docs/auth/api_keys).
- Open tracking is switched off (`tracking_open` false): mailgate ignores opens, and a tracking pixel is not wanted in the sites' mail.
- A 401 or 403 is treated as temporary on purpose: a wrong key, a restricted account or an unverified domain is fixable by the owner.

## Security and privacy notes

The API key is sent only in the `Api-Key` header to Sweego's HTTPS endpoint. It is stored encrypted (provider-setup.md) and is
never logged or stored in a message error. Error texts are cleaned of the recipient, Reply-To, subject, bodies and key.

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner enters the API key, the limit and window (suggested:
100 a day), the sending domains if wanted (PRV-017), and the webhook secret (webhooks.md).

## Verification

Nothing to verify: the adapter was removed on 2026-12-13. `ProviderAdaptersTests` checks that it is no longer offered (PRV-019).

## Known limitations

- Its key is not checked when the provider is saved (provider-setup.md PRV-021): Sweego documents no read-only request that works with a sending key alone.
- Domains are set up in the provider's dashboard, not on the Domains page (domains.md): its API documentation does not describe the whole domain setup.
- The contents of `swg_uids` in the send answer are not documented (only "object"); SWG-004 guesses that it maps each recipient to
  its id, which the webhooks carry as `swg_uid`. If it is not, delivery states may not attach to messages (suppression still works,
  because it goes by address).
- What Sweego answers when the free daily limit is used up is not documented; SWG-005 is a best guess. Mailgate counts its own
  sends against the limit, so it normally switches provider before Sweego refuses.
- Sweego's error body shape is not documented for every status; `detail` and `message` are read when present.

## Change log

- 2026-12-13: Removed at the owner's request (provider-setup.md PRV-019). Every SWG requirement is struck through.
- 2026-12-13: Noted that its key is not checked on save (PRV-021); no requirement changed.
- 2026-12-13: At the owner's request there is no shared From address (provider-setup.md PRV-004 removed): SWG-011, SWG-012 no longer mention it; the adapter sends from the message's From address (PRV-018).
- 2026-12-13: Noted that domains are set up in the dashboard (domains.md); no requirement changed.
- 2026-12-13: Initial spec and implementation (SWG-001 to SWG-012), at the owner's request (free plan with unlimited domains and webhooks).
