# Spec: Sending domains at the providers

Status: Implemented
ID prefix: DOM
Owner area: src/Mailgate.Core/Domains; src/Mailgate.Infrastructure/Dns; src/Mailgate.Infrastructure/Providers/*/…DomainSetup.cs; src/Mailgate.Api/Pages/Admin/Domains

## Purpose

Every site sends from its own domain (sites.md SIT-010), and each provider must have verified that domain before it may send for it.
Doing that by hand means adding each domain in every provider's dashboard and copying each provider's DNS records into the DNS zone.
The Domains page of the admin interface does it instead: it adds a domain at every provider whose API allows it, collects the DNS
records they ask for, adds them to the domain's Cloudflare zone after the owner confirms, asks the providers to check them, and lists a
provider as able to send for the domain once it reports the domain verified.

## Requirements

- **DOM-001** The admin interface MUST have a Domains page listing, as links, the domains of every site's From address and of every provider's sending domains, and a form to open any other domain, accepted by the rules of PRV-017. — tests: DomainAdminTests, AdminDomainsTests
- **DOM-002** The page for one domain MUST list every stored provider with its state for that domain: Verified, Waiting for DNS, Not added, Failed (with the provider's reason), "No domain setup key" when its adapter can set up domains but a credential it needs is missing, and "Set up in the provider's dashboard" when its adapter cannot set up domains. — tests: DomainAdminTests, AdminDomainsTests
- **DOM-003** The page MUST offer a tick box for each provider that can set up domains and has not added the domain yet (also one that lists it among its sending domains, as after a change of account), and "Add at the chosen providers" MUST add the domain at the ticked ones only, leaving every other provider as it is. It MUST be refused, changing nothing, when none is ticked or when the ticked providers together with the domain's providers (those that list it among their sending domains, PRV-017, or report it Waiting for DNS or Verified) would be more than 2 (PRV-028). Each addition MUST be recorded in the audit log as `domain.added` with the provider and the domain. — tests: DomainAdminTests, AdminDomainsTests
- **DOM-004** The page MUST show the DNS plan: every record the providers ask for (type, full name, value, purpose, which providers) and what mailgate would do with it: Present (already in the zone), Add, Update (the SPF record), Kept (an existing DMARC record), or Conflict (with the reason, never changed). — tests: DnsPlannerTests, DomainAdminTests, AdminDomainsTests
- **DOM-005** Record names given relative to the domain (`@`, empty, `mail._domainkey`, with or without a final dot) MUST be turned into full names; values MUST be compared without surrounding quotes, without the split of long TXT values into quoted strings, and for CNAME and MX without letter case and a final dot. — tests: DnsPlannerTests
- **DOM-006** SPF: the terms providers ask for in a `v=spf1` value MUST be merged into the one existing SPF record at that name, before its `all` term, keeping every existing term; when nothing is missing it is Present; when there is none it is added; when the name has more than one SPF record it is a Conflict. A merged record with more than 10 DNS lookup terms (`include`, `a`, `mx`, `ptr`, `exists`, `redirect`) MUST carry a warning. — tests: DnsPlannerTests
- **DOM-007** DMARC (`_dmarc.<domain>`): an existing record of any type MUST be kept unchanged; when there is none, the first DMARC value a provider asks for MUST be added. — tests: DnsPlannerTests
- **DOM-008** A CNAME MUST be a Conflict when its name already has any record other than the same CNAME; a TXT or MX MUST be a Conflict when its name has a CNAME; a DKIM TXT (`._domainkey.` in its name) MUST be a Conflict when its name has a TXT record with another value; an MX MUST be a Conflict when its name has an MX record with another target. — tests: DnsPlannerTests
- **DOM-009** Records the providers ask for in the same form MUST appear once, naming every provider that asked. — tests: DnsPlannerTests
- **DOM-010** Applying the plan MUST need a ticked confirmation, MUST work out the plan again on the server (never from the form), and MUST then only add the records marked Add and update the SPF record marked Update; it MUST NOT delete a record, change any other record, or touch a Conflict or a Kept record. Each change MUST be recorded in the audit log as `dns.record.added` or `dns.record.updated` with the record's type and name. — tests: DomainAdminTests, AdminDomainsTests
- **DOM-011** Records MUST be added to Cloudflare as DNS only (`proxied` false) with automatic TTL and a comment naming mailgate and the providers. TXT values MUST be sent quoted, split into quoted strings of at most 255 characters. — tests: CloudflareZonesTests
- **DOM-012** The zone MUST be found by asking Cloudflare for the domain and then each parent domain; when none is found the page MUST say so and offer no changes. — tests: CloudflareZonesTests, DomainAdminTests
- **DOM-013** The Cloudflare API token MUST be set and removed on the Domains page, MUST be 20 to 200 characters of letters, digits, `-` and `_`, MUST be stored only encrypted as provider credentials are (PRV-012), MUST never be shown again or written to a log or the audit log, and setting or removing it MUST be recorded as `dns.token.set` or `dns.token.removed`. Without a token the page MUST still show the plan's records, for the owner to add by hand. — tests: DomainAdminTests, SqlDnsSettingsTests, AdminDomainsTests
- **DOM-014** "Check verification" MUST ask every provider that has the domain to check its DNS and MUST show the new state. When a provider reports the domain verified, the domain MUST be added to that provider's sending domains (PRV-017) if it is not listed and fewer than 2 providers list it (PRV-028), the roster MUST be refreshed, and it MUST be recorded as `domain.verified`; when 2 providers list it already, the page MUST say that the provider verified it but was not given it. — tests: DomainAdminTests, AdminDomainsTests
- **DOM-015** A provider's answer MUST NOT stop the page: an error, refusal, timeout or unreadable answer from one provider MUST show as that provider's Failed state, and Cloudflare errors MUST be shown as a message; neither MUST contain a credential. — tests: DomainAdminTests, CloudflareZonesTests, BrevoDomainSetupTests
- **DOM-016** Mailgate MUST NOT delete a domain at a provider, delete or replace a DNS record other than the SPF update, or proxy a record. — tests: DomainAdminTests, CloudflareZonesTests
- **DOM-017** Every Domains page and form MUST be behind the owner's sign-in and the admin network rules, and every form MUST carry the antiforgery token, as the other admin pages. — tests: AdminDomainsTests

### Domain health

- **DOM-018** Public DNS MUST be read through Cloudflare's DNS-over-HTTPS JSON API (`GET https://cloudflare-dns.com/dns-query?name=…&type=…` with `accept: application/dns-json`), taking only the `Answer` entries of the type asked for. Status 0 with no such entry means no records, status 3 (NXDOMAIN) means the name does not exist, and any other status, an HTTP error, a timeout or an unreadable answer means the lookup failed. TXT values MUST be read as DOM-005 says, and an MX answer as its target. — tests: CloudflareDohResolverTests
- **DOM-019** SPF: the domain MUST have exactly one `v=spf1` TXT record; none is a Warning and more than one an Error. The terms that make DNS lookups (`include`, `a`, `mx`, `ptr`, `exists` and the `redirect` modifier) MUST be counted in that record and, followed recursively, in the SPF record of every `include` and `redirect` target, each target read once. More than 10 is an Error and 9 or 10 a Warning (RFC 7208 section 4.6.4). An `include` or `redirect` target without an SPF record is an Error, and more than 2 targets that do not exist or have no records (void lookups) is an Error. A target written with a macro (`%{`) is counted but not followed. — tests: SpfCheckTests
- **DOM-020** DMARC: `_dmarc.<domain>` MUST have exactly one `v=DMARC1` TXT record; none is a Warning and more than one an Error. A policy of `p=none` is Information: receivers report on the domain's mail but do not act on it. — tests: DomainHealthCheckTests
- **DOM-021** Provider records: for every provider that has the domain (Waiting for DNS or Verified, DOM-002), every record it asks for MUST be found in public DNS, compared as DOM-005 says (TXT values also without spaces, which DKIM ignores); a missing one is an Error naming the provider, the record type and its full name. An SPF value asked for at the domain itself is found when the domain's SPF record holds every `include` it asks for; one asked for at another name (such as a provider's bounce subdomain, `send.<domain>` at Resend) when that name has exactly one SPF record and it holds every `include` asked for. A DMARC record is found when the domain has any DMARC record (DOM-007, DOM-020). — tests: DomainHealthCheckTests
- **DOM-022** A provider that lists the domain among its sending domains (PRV-017) but does not report it Verified MUST be an Error naming the provider, because rotation hands it mail it may refuse. A provider whose answer failed (DOM-015) and a DNS lookup that failed (DOM-018) MUST each be a Warning saying what could not be checked, never an Error about a missing record. — tests: DomainHealthCheckTests
- **DOM-023** The check MUST run for every domain of DOM-001 two minutes after start and then every `Mailgate:DomainHealth:IntervalHours` hours (default 24, at least 1); a run that fails MUST be logged with its error type and reason and tried again an hour later. `Mailgate:DomainHealth:Enabled` false MUST switch the timed check off (Check now still works). Each domain's last result (its time and findings) MUST be stored in the database in place of the previous one. — tests: DomainHealthMonitorTests, SqlDomainHealthStoreTests, AdminDomainsTests, DomainHealthSettingsTests
- **DOM-024** A Warning or Error that was not in the domain's previous stored result MUST raise an alert (alerts.md ALR-015); one that is still there MUST NOT raise it again, and Information MUST NOT raise one. — tests: DomainHealthMonitorTests
- **DOM-025** The Domains page MUST show for each domain the time of its last check and its worst finding (OK, Information, Warning or Error). The page for one domain MUST list every finding of its last check with its severity, and MUST offer "Check now", which checks that domain at once, stores the result and raises alerts as DOM-023 and DOM-024 say, and is recorded in the audit log as `domain.checked` with the domain as target. — tests: DomainHealthMonitorTests, AdminDomainsTests

## Behaviour and edge cases

- Which adapters can set up domains, and which credential each uses, is in each adapter's spec: Brevo (BRV), Mailjet (MLJ), Resend
  (RSD), AhaSend (AHS), Maileroo (MLR), Emailit (EIT).
- Providers ask only for the records they require. Optional records (link tracking, a provider's MX at the apex for inbound mail)
  are not asked for, because mailgate does not track opens or clicks and the domains keep their own mail servers.
- The plan is worked out from what each provider reports and what the zone holds at that moment; a provider whose state is Failed
  adds nothing to it.
- Adding a domain at a provider that already has it is not an error: the provider's existing setup is read instead.
- Once a domain is in a provider's sending domains, rotation sends a site's mail through that provider only if the site's domain is
  listed (ROT-015). The owner can still edit the list on the provider's page.

## Security and privacy notes

- The Cloudflare token can change DNS records. The owner should create it with Cloudflare's "Edit zone DNS" template, limited to the
  zones of the sites' domains. It is stored with AES-256-GCM under `Mailgate:Secrets:Key`, like provider credentials, and is sent only
  in the `Authorization` header to `https://api.cloudflare.com/client/v4/`.
- Domain setup keys (the providers' account-level keys) are stored as provider credentials (PRV-012) and are sent only to the
  provider's own HTTPS API.
- The page is part of the admin interface: LAN only, owner sign-in, HTTPS (access.md). No record value is secret, so values are shown
  and audited by type and name only.

## Configuration

The Cloudflare token is entered on the Domains page; domain setup keys on each provider's page. The domain health check (DOM-023) has two settings:

- `Mailgate:DomainHealth:Enabled` (default `true`): run the check on a timer. Check now works either way.
- `Mailgate:DomainHealth:IntervalHours` (default `24`, at least `1`): hours between timed checks.

The health check sends each domain name it checks, and the names in its SPF includes, to Cloudflare's public resolver (1.1.1.1). They are
public DNS names, and the zones are at Cloudflare already.

## Verification

Unit tests drive `DnsPlanner` and `DomainAdmin` with doubles, each provider's domain setup and the Cloudflare client through a fake
HTTP handler, and the pages through the test host. No test calls Cloudflare or a provider. With real accounts the owner checks that
each provider moves from Waiting for DNS to Verified and that Cloudflare shows the records as DNS only. The health check's DNS client is tested
against recorded answers of the DNS-over-HTTPS JSON API; its format was checked against a live answer on 2026-12-18 (TXT data is quoted,
record types are numeric).

## Known limitations

- The SPF lookup count covers the record's own terms, not the lookups inside each `include`.
- A domain is never removed from a provider or the zone by mailgate; that is done in the provider's dashboard and in Cloudflare.
- Only Cloudflare is supported as the DNS host.

## Change log

- 2026-12-19: Emailit sets up domains too (emailit.md EIT-012); no requirement changed.
- 2026-12-19: At the owner's request each domain has at most 2 providers (provider-setup.md PRV-028): DOM-003 adds the domain only at the providers the owner ticks, and DOM-014 lists a verified domain on a provider only while fewer than 2 list it. A ticked provider that lists the domain but lacks it at its side is added and counted once.
- 2026-12-19: DOM-021 looks for an SPF value at the name the provider asks for it, not always at the domain: Resend's SPF record at `send.<domain>` was reported missing although public DNS had it.
- 2026-12-18: New DOM-018 to DOM-025, at the owner's request: a daily domain health check (SPF lookups, DMARC, the providers' records in public DNS, verification) through Cloudflare's DNS-over-HTTPS JSON API, with alerts for new problems and a Check now button.
- 2026-12-13: Postmark removed from mailgate (provider-setup.md PRV-019); no requirement changed.
- 2026-12-13: Sweego removed from mailgate (provider-setup.md PRV-019); no requirement changed.
- 2026-12-13: DOM-001 no longer lists a shared From address (there is none, provider-setup.md PRV-004 removed).
- 2026-12-13: SMTP2GO removed from mailgate (provider-setup.md PRV-019); no requirement changed.
- 2026-12-13: Elastic Email removed from mailgate (provider-setup.md PRV-019); no requirement changed.
- 2026-12-13: New spec, at the owner's request: set up sending domains at the providers and in Cloudflare from the admin interface (DOM-001 to DOM-017).
