# Spec: Admin interface

Status: Draft
ID prefix: ADM
Owner area: server-rendered pages (ASP.NET Core Razor Pages, see Decisions) in the mailgate process; sites, message-log and suppression reads and writes go through Mailgate.Core interfaces, so Core gains no framework dependency

## Purpose

Today the owner runs mailgate by editing `config/mailgate.json` and restarting, reading SQL tables to see what happened to a
message, and deleting rows to un-suppress an address. The admin interface is a small, private web interface for the one owner
to manage sites and their keys, see the message log, see how much of each provider's free quota is used, and manage the
suppression list. It is never used by sites and never reachable from the public internet.

> **This spec is a draft.** The requirements below are proposals to review. The UI technology is decided (see Decisions); four
> other decisions are still open (see Open questions). Nothing here is built.

## Requirements

Every requirement below cites `manual` as a placeholder. Test first: when a requirement is accepted, its failing test is
written and the line is changed to name that test class (the spec consistency test only accepts classes that exist).

### Access and sign-in

- **ADM-001** The admin interface MUST be off unless `Mailgate:Admin:Enabled` is true (default false). When off, no admin path MUST answer anything other than what an unknown path answers. — tests: manual
- **ADM-002** Every admin path MUST be subject to the same network check as the site API (ACS-001, ACS-005, ACS-006) and MUST NOT be reachable through the webhook paths' exemption. — tests: manual
- **ADM-003** Every admin page and action except sign-in MUST require a signed-in owner. An unauthenticated request MUST be sent to sign-in (pages) or refused with 401 (actions) and MUST reveal nothing about the data behind it. — tests: manual
- **ADM-004** There MUST be exactly one owner account. There MUST be no self-registration path. Its password MUST be stored only as a salted slow hash, and a password shorter than 14 characters MUST be refused when it is set. — tests: manual
- **ADM-005** Signing in MUST need a second factor in addition to the password. — tests: manual
- **ADM-006** A wrong user name, a wrong password and a wrong second factor MUST all give the same answer. Failed sign-ins MUST be limited by caller address and by account (temporary lockout) and MUST be logged with the caller's address and without the password or code. — tests: manual
- **ADM-007** The session cookie MUST be HttpOnly, Secure and SameSite=Strict, MUST expire after a set idle time, and MUST be invalidated on sign-out. — tests: manual
- **ADM-008** Every state-changing admin action MUST be protected against cross-site request forgery, and a form post without a valid token MUST be refused. — tests: manual
- **ADM-009** Admin responses MUST keep the headers of ACS-009 (no-store, nosniff, no framing, no referrer). Their Content-Security-Policy MUST allow no script at all, and only same-origin styles, images and form submissions. — tests: manual

### Sites and keys

- **ADM-010** The sites page MUST list each site's id, display name, default Reply-To, rate limit, bound networks, enabled state and when its key was last created. It MUST NOT show a key or a key hash. — tests: manual
- **ADM-011** Creating a site MUST validate its fields by the rules of SIT-004 and ACS-013, generate a random 256-bit key, show that key exactly once, and store only its SHA-256 hash. — tests: manual
- **ADM-012** Editing a site's display name, Reply-To, rate limit or networks MUST take effect without restarting mailgate. — tests: manual
- **ADM-013** Rotating a site's key MUST show the new key exactly once and MUST stop the old key from working at once. — tests: manual
- **ADM-014** Disabling a site MUST make its key behave like an unknown key (HTTP 401) and MUST keep its message history. — tests: manual

### Message log and provider usage

- **ADM-020** The message log MUST list messages newest first, in pages, each with id, site, status, attempts, provider, created time, sent time, delivery state, delivery detail and last error. — tests: manual
- **ADM-021** The log MUST be filterable by site, status, delivery state and date range. — tests: manual
- **ADM-022** The log MUST NOT show any message body or subject. Whether it shows the recipient is an open question (default: it does not). — tests: manual
- **ADM-023** A providers page MUST show, per provider in priority order, the messages sent in the current quota window, its limit, its window end, and whether it is marked exhausted and until when. It MUST be read-only. — tests: manual

### Suppression list

- **ADM-030** The suppression page MUST list entries with address, reason, source and time, newest first, in pages, and MUST allow searching by address. — tests: manual
- **ADM-031** Removing an entry MUST need an explicit confirmation naming the address, MUST take effect for the next send, and MUST be recorded in the audit log. — tests: manual

### Audit and safety

- **ADM-040** Every sign-in, failed sign-in, sign-out and state-changing action (site created, edited, key rotated, site disabled, suppression removed) MUST be recorded with time, action, target and caller address. The record MUST NOT contain a key, a hash, a password, a code or message content. — tests: manual
- **ADM-041** The audit log MUST be viewable in the admin interface and MUST NOT be editable or deletable from it. — tests: manual
- **ADM-042** All admin input MUST be validated on the server and all output MUST be encoded for where it is shown. — tests: manual
- **ADM-043** Enabling the admin interface MUST NOT change the behaviour of `/v1/*`, `/webhooks/*` or `/healthz`. — tests: manual
- **ADM-044** Every admin page and action MUST work with JavaScript disabled, and no admin page MUST load any script, font or other resource from another host. — tests: manual

## Behaviour and edge cases

- **Where it is served.** Under its own path prefix (for example `/admin`), so the proxy can keep it off the public webhook host. The deployment guide
  already publishes only `/webhooks/` to the internet, so the admin interface is private by that rule as well as by ADM-002.
- **Keys are shown once.** After creating a site or rotating its key the page shows the key a single time with a warning. Mailgate keeps only the hash and cannot show it again.
- **Messages in flight.** Rotating or disabling a key never touches messages already accepted; they are still sent.
- **Locked out.** If the owner loses the password or second factor, recovery is done outside the interface (a documented command or setting on the host), never through a
  "forgot password" email, because mailgate is the mail system and there must be no recovery path that anyone but the host's owner can reach.
- **Empty states.** A fresh install shows empty lists and a prompt to add the first site; the log and suppression pages show "nothing yet".

## Security and privacy notes

The admin interface is the most powerful door in mailgate (it can create keys and un-suppress addresses), so it is the most protected: network check first
(ADM-002), then password and second factor (ADM-004 to ADM-006), then a session with CSRF protection (ADM-007, ADM-008). It adds a place where the owner types a
password, so the proxy must serve it over TLS only and the cookie is Secure.

What it stores: the owner's password hash, the second factor's secret, the audit log and (if site settings move to the database, see Open questions) site settings and key hashes.
What it deliberately never stores, logs or shows: plain keys after creation, passwords, one-time codes, message subjects and bodies.

## Configuration

- `Mailgate:Admin:Enabled`: default false (ADM-001).
- Further settings (session idle time, lockout rules, how the owner account is created) depend on the open questions and are listed here once decided.

## Verification

Written test-first once the open questions are decided: unit tests for the Core rules (key creation, hashing, validation, filtering), integration tests against real SQL
Server for the stores, and tests through the real HTTP pipeline for sign-in, network refusal, CSRF, headers and the "off by default" rule. Browser-level checks for the pages
are done by hand in Chrome against a local instance. Until then every requirement cites `manual` (see Requirements).

## Decisions

- **2026-12-05, UI technology: server-rendered pages (ASP.NET Core Razor Pages), chosen by the owner.** Checked against Microsoft's official documentation:
  Razor Pages is Microsoft's page-based model for server-rendered UI and is part of ASP.NET Core itself, so it needs no extra package and no new licence (.NET is
  open source under the MIT licence). ASP.NET Core follows the .NET release it ships with, and .NET 10 is a Long Term Support release supported until November 2028.
  Razor Pages validates antiforgery tokens by default. Consequences: one deployable and no second service; pages need no JavaScript (ADM-044), which allows a
  script-free Content-Security-Policy (ADM-009). The requirements were written to hold for any server-rendered approach, so they are unchanged except ADM-008, ADM-009 and the new ADM-044.

## Open questions

These need the owner's decision before the requirements can be accepted and tests written.

2. **Where sites live.** Sites are read from `config/mailgate.json` at startup (sites.md). Editing them in the interface (ADM-012, ADM-013) means either moving them into the database
   (the interface edits them; the file only seeds the first start) or keeping the file as the source and making the interface read-only for sites. The recommendation is the database,
   which changes `sites.md` (SIT) and the OPS configuration, and is done in the same commits as the code.
3. **How the owner signs in.** Options: ASP.NET Core Identity with an authenticator-app code (TOTP), or a smaller purpose-built sign-in. Also how the one account is created: for example
   from a secret in `.env` on first start. Whatever is chosen must be checked against the official documentation before building.
4. **Recipients in the log.** The status API deliberately never returns recipients (API-006, API-009). The log could show them masked (`a***@example.com`), in full, or not at all.
   The draft says not at all; showing them means storing or reading content that the rest of mailgate avoids exposing.
5. **Adding and retaining.** Whether the owner may add a suppression entry by hand (a reason of "manual") and whether old messages should be purged after some time (nothing purges them today,
   so the log and the database grow without limit).

## Known limitations

- It is a draft: nothing described here exists yet.
- One owner only: no roles, no extra users, no per-site logins.
- It does not edit provider order, quotas or credentials; those stay in configuration (restart needed).
- It cannot resend, cancel or edit a queued message.
- It does not show message content.

## Change log

- 2026-12-05: Initial draft (ADM-001 to ADM-043), with five open questions. No code yet.
- 2026-12-05: UI technology decided: server-rendered Razor Pages. Tightened ADM-008 and ADM-009, added ADM-044 (no JavaScript, no external resources), added the Decisions section.
