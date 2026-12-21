# Spec: ZeptoMail provider adapter

Status: Implemented
ID prefix: ZPM
Owner area: src/Mailgate.Infrastructure/Providers/ZeptoMail; src/Mailgate.Infrastructure/Providers/ProviderAdapters.cs (registration)

## Purpose

Sends one queued message through ZeptoMail's email API (Zoho's transactional email service, now sold as part of Zoho CPaaS) and
translates its answer into the outcomes the dispatcher understands (see queue.md). ZeptoMail has no monthly free plan: a new account's
first credit is free, 10,000 emails valid for 6 months, at most 100 a day until Zoho reviews the account, for up to 100 domains, with
no card on file and no ZeptoMail branding, and with webhooks for bounces and spam complaints (webhooks.md HOK-140 to HOK-143).

## Requirements

- **ZPM-001** The adapter MUST POST to `{data center}/v1.1/email` with `Authorization: Zoho-enczapikey <token>` and a JSON body with `from` (`address` the message's From address, `name` the site's display name only when one is left after ZPM-002), `to` (each To address as `{"email_address": {"address"}}`), `subject`, `htmlbody` and `textbody` (each only when not empty), `reply_to` (`[{"address"}]`) only when set, and `track_opens` and `track_clicks` false, so ZeptoMail rewrites no links and adds no tracking pixel. — tests: ZeptoMailProviderTests
- **ZPM-002** A display name MUST be reduced to letters, digits, spaces and `. - _ ' &`; when nothing is left `from.name` MUST be left out. — tests: ZeptoMailProviderTests
- **ZPM-003** A 2xx answer MUST be reported as sent, with the answer's `request_id` as the provider message id (the webhooks carry the same `request_id`, HOK-143); an answer without one, or that cannot be read, is still sent. — tests: ZeptoMailProviderTests
- **ZPM-004** An error naming `LE_101` (credits expired), `LE_102` (credits used up), `SM_133` (the limit before the account is reviewed) or `SMI_115` (the daily limit), as its code or as one of its details' codes, MUST be reported as quota exhausted, whatever the HTTP status. — tests: ZeptoMailProviderTests
- **ZPM-005** HTTP 401 and 403, and an error naming `SERR_157` (wrong token), `SM_111` (sender domain not verified), `SM_128` (account not reviewed), `AE_101` (account blocked) or `SERR_156` (sending IP not allowed), MUST be reported as a temporary failure saying the key, account or sender needs attention. — tests: ZeptoMailProviderTests
- **ZPM-006** Other 4xx answers (except 408 and 429) MUST be reported as a permanent failure naming the status, ZeptoMail's error code and its message. — tests: ZeptoMailProviderTests
- **ZPM-007** HTTP 408, 429, any 5xx, a network error and a timeout MUST be reported as temporary failures. Cancellation requested by the caller MUST propagate. — tests: ZeptoMailProviderTests
- **ZPM-008** Failure details MUST NOT contain a recipient, the Reply-To address, the subject, a body, a file name or the token. — tests: ZeptoMailProviderTests
- **ZPM-009** The adapter MUST refuse to be built without a token, naming the setting. A message without a From address MUST fail permanently without calling ZeptoMail (provider-setup.md PRV-018). — tests: ZeptoMailProviderTests
- **ZPM-010** Adding `zeptomail` on the Providers page MUST ask for the data center (a choice: `us`, `eu`, `in`, `au`, `jp`, `ca`, `uk`, `ae`, `sg`, `sa`; `us` first) and the Send Mail token, MUST be refused while the token is missing, MUST offer no domain setup and no key check, and its suggested limit MUST be 100 a day. — tests: ProviderAdaptersTests
- **ZPM-011** The data center MUST pick the API host: `us` `https://cpaas.zoho.com/`, `eu` `https://cpaas.zoho.eu/`, `in` `https://cpaas.zoho.in/`, `au` `https://cpaas.zoho.com.au/`, `jp` `https://cpaas.zoho.jp/`, `ca` `https://cpaas.zohocloud.ca/`, `uk` `https://cpaas.zoho.uk/`, `ae` `https://cpaas.zoho.ae/`, `sg` `https://cpaas.zoho.sg/`, `sa` `https://cpaas.zoho.sa/`; an empty value means `us`, and any other value MUST refuse to build the sender, naming the setting. — tests: ProviderAdaptersTests
- **ZPM-012** Every To address MUST go in `to`, CC addresses in `cc` and BCC addresses in `bcc` (each `[{"email_address": {"address"}}]`, `cc` and `bcc` only when not empty), and every file in `attachments` as `{"name", "mime_type", "content": <base64>}`. — tests: ZeptoMailProviderTests
- **ZPM-013** A token pasted with ZeptoMail's `Zoho-enczapikey ` prefix (as its setup page shows it) MUST be used without the prefix doubled. — tests: ZeptoMailProviderTests

## Behaviour and edge cases

- The adapter name is `zeptomail`. It is added on the admin interface's Providers page.
- Free credit (checked 2026-12-21 at https://www.zoho.com/zeptomail/pricing.html and in ZeptoMail's help, "Can I immediately start
  sending out emails once I create my account?"): the first credit is free, one credit is 10,000 emails, and credits expire after
  6 months. Until the account is reviewed, the free credit is limited to 100 emails a day. Credits are not renewed for free, so once the
  credit is used up or expires ZeptoMail answers `LE_102` or `LE_101` and rotation passes it over (ZPM-004) until credits are bought.
- Mailgate counts the 100 a day (suggested limit); the 10,000 and the expiry are found by ZeptoMail's answers (ZPM-004).
- Sending works only from a domain verified in ZeptoMail and added to the Mail Agent the token belongs to (`SM_111`, ZPM-005). The
  domain needs a DKIM TXT record and a CNAME for the bounce address; ZeptoMail asks for no SPF change.
- ZeptoMail documents no domain API and no read-only request a Send Mail token may make, so domains are added in ZeptoMail's own
  pages and the key check reports that the key was not checked (PRV-021).
- ZeptoMail sends one request for all recipients and returns one `request_id`; delivery reports match it together with the recipient
  (delivery.md DLV-009).
- A 401, 403, unverified domain or unreviewed account is temporary on purpose: the owner can fix the token, the domain or the account.

## Security and privacy notes

The token is sent only in a request header to ZeptoMail's HTTPS endpoint for the chosen data center. It is stored encrypted
(provider-setup.md) and is never logged or stored in a message error. Error texts are cleaned of the recipients, Reply-To, subject,
bodies, file names and token, and shortened. Open and click tracking are switched off per message (ZPM-001).

## Configuration

Nothing in configuration. On the admin interface's Providers page the owner picks the data center (the one the Zoho account lives
in), enters the Send Mail token (ZeptoMail: Mail Agents, the agent, SMTP/API, Send Mail token), the limit and window (suggested: 100
a day), the sending domains if wanted (PRV-017), and a webhook secret the owner makes up (webhooks.md HOK-140).

## Verification

Unit tests drive the adapter through a fake HTTP handler; no test calls ZeptoMail. A real send is a manual check once a domain is
verified in ZeptoMail.

## Known limitations

- ZeptoMail's error pages list the error codes but not the HTTP status of each, and show two error shapes (`error.code` with
  `error.details[].code`, and `data.error_code`); the adapter reads both and goes by the codes first (ZPM-004, ZPM-005).
- Whether the daily limit before review answers `SM_133` or `SMI_115` is not documented; both are quota exhausted.
- The free credit is one-time: after 6 months, or 10,000 emails, ZeptoMail sends only with bought credits.
- No real send has been made through this adapter yet.

## Change log

- 2026-12-21: Initial spec and implementation (ZPM-001 to ZPM-013), at the owner's request: free credit for up to 100 domains, no
  card, no branding (provider-setup.md PRV-019).
