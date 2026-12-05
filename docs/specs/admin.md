# Spec: Admin interface

Status: Draft
ID prefix: ADM
Owner area: server-rendered pages (ASP.NET Core Razor Pages, see Decisions) in the mailgate process; sites, message-log and suppression reads and writes go through Mailgate.Core interfaces, so Core gains no framework dependency

## Purpose

Today the owner runs mailgate by editing `config/mailgate.json` and restarting, reading SQL tables to see what happened to a
message, and deleting rows to un-suppress an address. The admin interface is a small, private web interface for the one owner
to manage sites and their keys, see the message log, see how much of each provider's free quota is used, and manage the
suppression list. It is never used by sites and never reachable from the public internet.

> **This spec is a draft.** The requirements below are proposals to review. All the decisions it needed are made (see Decisions): UI technology, owner sign-in,
> owner account setup, where sites live, recipients in the log, manual suppression entries and retention. Only the stored sites (ADM-015 to ADM-018, ADM-070) are built; the rest is not.

## Requirements

Every requirement below cites `manual` as a placeholder. Test first: when a requirement is accepted, its failing test is
written and the line is changed to name that test class (the spec consistency test only accepts classes that exist).

### Access and sign-in

- **ADM-001** The admin interface MUST be off unless `Mailgate:Admin:Enabled` is true (default false). When off, no admin path MUST answer anything other than what an unknown path answers. — tests: manual
- **ADM-002** Every admin path MUST be subject to the same network check as the site API (ACS-001, ACS-005, ACS-006) and MUST NOT be reachable through the webhook paths' exemption. — tests: manual
- **ADM-003** Every admin page and action except sign-in MUST require a signed-in owner. An unauthenticated request MUST be sent to sign-in (pages) or refused with 401 (actions) and MUST reveal nothing about the data behind it. — tests: manual
- **ADM-004** There MUST be exactly one owner account. Apart from the one-time setup of ADM-050, there MUST be no way to register an account. Its password MUST be stored only as a salted slow hash, and a password shorter than 14 characters MUST be refused when it is set. — tests: manual
- **ADM-005** Signing in MUST need a second factor in addition to the password: a time-based one-time code (TOTP) from an authenticator app. A recovery code (ADM-053) MUST be accepted in place of the code, once each. — tests: manual
- **ADM-006** A wrong user name, a wrong password and a wrong second factor MUST all give the same answer. Failed sign-ins MUST be limited by caller address and by account (temporary lockout) and MUST be logged with the caller's address and without the password or code. — tests: manual
- **ADM-007** The session cookie MUST be HttpOnly, Secure and SameSite=Strict, MUST expire after a set idle time, and MUST be invalidated on sign-out. — tests: manual
- **ADM-008** Every state-changing admin action MUST be protected against cross-site request forgery, and a form post without a valid token MUST be refused. — tests: manual
- **ADM-009** Admin responses MUST keep the headers of ACS-009 (no-store, nosniff, no framing, no referrer). Their Content-Security-Policy MUST allow no script at all, and only same-origin styles, images and form submissions. — tests: manual

### Owner account setup

- **ADM-050** While the admin interface is enabled and no owner account exists, a setup page MUST let the first visitor create the owner account. Once an owner account exists, the setup page MUST NOT exist (it MUST answer like an unknown path) and no other path MUST create an account. — tests: manual
- **ADM-051** The setup page MUST be subject to the network check of ADM-002, and two setups at the same moment MUST end with exactly one owner account. — tests: manual
- **ADM-056** When mailgate starts with the admin interface enabled and no owner account, it MUST generate a random one-time setup code of at least 128 bits, write it to the log once, and keep it in memory only (never in the database or a file). The setup page MUST refuse every setup that does not carry that code, and a restart before setup finishes MUST replace the code with a new one. — tests: manual
- **ADM-057** The setup code MUST be compared in constant time, wrong codes MUST be limited and logged like failed sign-ins (ADM-006) without the code that was typed, and once the owner account exists the code MUST stop working and MUST NOT be written to any log again. — tests: manual
- **ADM-052** Setup MUST show the authenticator secret key as text (no script, no QR code) and MUST NOT make the account usable until the owner has entered a valid code from the authenticator app. A setup left unfinished MUST NOT leave a usable account and MUST be restartable. — tests: manual
- **ADM-053** Setup MUST show ten single-use recovery codes exactly once, after the first valid code. — tests: manual
- **ADM-054** Creating the owner account MUST be recorded in the audit log (ADM-040) with the caller's address. — tests: manual
- **ADM-055** Resetting the owner (after a lost password, authenticator or recovery codes) MUST be possible only from the host, by a documented command or database action, and MUST NOT be possible from the interface or by email. After a reset nobody MUST be able to sign in until setup (ADM-050) has been completed again. — tests: manual

### Sites and keys

- **ADM-010** The sites page MUST list each site's id, display name, default Reply-To, rate limit, bound networks, enabled state and when its key was last created. It MUST NOT show a key or a key hash. — tests: manual
- **ADM-011** Creating a site MUST validate its fields by the rules of SIT-004 and ACS-013, generate a random 256-bit key, show that key exactly once, and store only its SHA-256 hash. — tests: manual
- **ADM-012** Editing a site's display name, Reply-To, rate limit or networks MUST take effect for the next request, without restarting mailgate. — tests: manual
- **ADM-013** Rotating a site's key MUST show the new key exactly once and MUST stop the old key from working at once. — tests: manual
- **ADM-014** The sites page MUST let the owner disable a site and enable it again, and disabling MUST keep the site's message history. — tests: manual
- **ADM-070** A disabled site's key MUST behave like an unknown key (HTTP 401) while other sites keep working, and its id and key hash MUST stay taken. — tests: StoredSitesTests, SiteDirectoryTests, ApiKeyAuthenticatorTests
- **ADM-015** Sites MUST be stored in the database, and the database MUST be the only source of sites once the admin interface exists. — tests: StoredSitesTests, SqlSiteStoreTests
- **ADM-016** On start, when the database holds no sites and `Mailgate:Sites` (the config file) lists some, mailgate MUST import them once, keeping their key hashes so that no site needs a new key. After that the file's `Mailgate:Sites` MUST be ignored and a warning naming the setting MUST be logged at each start while it is still present. — tests: StoredSitesTests, SiteSeederTests, SqlSiteStoreTests
- **ADM-017** A site's id MUST NOT change after creation and MUST NOT be reused, even by a disabled site, because messages refer to it. A site MUST NOT be deleted, only disabled. — tests: SqlSiteStoreTests
- **ADM-018** The rules of SIT-004 (unique ids, unique 64-hex key hashes, rate limit of at least 1), SIT-007 (field lengths) and ACS-013 (valid networks) MUST hold for every stored site: a site that breaks one MUST stop the load or the first-start import, naming the site, and nothing from an import MUST be stored. — tests: ApiKeyAuthenticatorTests, SiteRecordTests, SiteDirectoryTests, SiteSeederTests, StoredSitesTests
- **ADM-019** An edit made in the interface that breaks one of those rules MUST be refused with a message naming the field, and MUST change nothing. — tests: manual

### Message log and provider usage

- **ADM-020** The message log MUST list messages newest first, in pages, each with id, site, status, attempts, provider, created time, sent time, delivery state, delivery detail and last error. — tests: manual
- **ADM-021** The log MUST be filterable by site, status, delivery state and date range. — tests: manual
- **ADM-022** The log MUST NOT show any message body or subject. It MUST show a recipient only masked: the first character of the part before the `@`, then `***`, then the domain in full (`a***@example.com`). — tests: manual
- **ADM-024** The log MUST be searchable by recipient only with a full address, matched exactly after trimming and ignoring case (as SUP-001). It MUST NOT offer partial, prefix or wildcard recipient search, which would let someone list addresses by guessing. — tests: manual
- **ADM-023** A providers page MUST show, per provider in priority order, the messages sent in the current quota window, its limit, its window end, and whether it is marked exhausted and until when. It MUST be read-only. — tests: manual

### Suppression list

- **ADM-030** The suppression page MUST list entries with address, reason, source and time, newest first, in pages, and MUST allow searching by address. — tests: manual
- **ADM-031** Removing an entry MUST need an explicit confirmation naming the address, MUST take effect for the next send, and MUST be recorded in the audit log. — tests: manual
- **ADM-032** Adding an entry by hand MUST validate the address by the rules API-004 applies to `to`, MUST record the reason Manual and the source admin, MUST keep an existing entry unchanged (SUP-003), and MUST be recorded in the audit log. — tests: manual

### Retention

Stored messages hold the recipient, subject and full bodies (which can include password-reset and confirmation links), and nothing removes them today. These requirements are queue behaviour that
the admin work introduces; they are specified here and move into queue.md when built.

- **ADM-060** A background job MUST clean up stored messages once at start and then at least once a day. — tests: manual
- **ADM-061** For a message that has reached a final state (Sent, Failed or Suppressed), the job MUST blank its subject, HTML body and text body once `ContentDays` (default 7) have passed since it reached that state. The recipient, status, provider and delivery information MUST be kept. — tests: manual
- **ADM-062** The job MUST delete the whole message once `RowDays` (default 90) have passed since it reached its final state. — tests: manual
- **ADM-063** The job MUST NOT change or delete a message that is Queued or Sending, whatever its age. — tests: manual
- **ADM-064** `Mailgate:Retention:ContentDays` and `Mailgate:Retention:RowDays` MUST each be at least 1, and `RowDays` MUST NOT be less than `ContentDays`; otherwise startup MUST fail with a message naming the setting. — tests: manual
- **ADM-065** The job MUST log only how many messages it blanked and deleted, never a recipient, subject or body. — tests: manual

### Audit and safety

- **ADM-040** Every sign-in, failed sign-in, sign-out and state-changing action (site created, edited, key rotated, site disabled, suppression added, suppression removed) MUST be recorded with time, action, target and caller address. The record MUST NOT contain a key, a hash, a password, a code or message content. — tests: manual
- **ADM-041** The audit log MUST be viewable in the admin interface and MUST NOT be editable or deletable from it. — tests: manual
- **ADM-042** All admin input MUST be validated on the server and all output MUST be encoded for where it is shown. — tests: manual
- **ADM-043** Enabling the admin interface MUST NOT change the behaviour of `/v1/*`, `/webhooks/*` or `/healthz`. — tests: manual
- **ADM-044** Every admin page and action MUST work with JavaScript disabled, and no admin page MUST load any script, font or other resource from another host. — tests: manual

## Behaviour and edge cases

- **Where it is served.** Under its own path prefix (for example `/admin`), so the proxy can keep it off the public webhook host. The deployment guide
  already publishes only `/webhooks/` to the internet, so the admin interface is private by that rule as well as by ADM-002.
- **Keys are shown once.** After creating a site or rotating its key the page shows the key a single time with a warning. Mailgate keeps only the hash and cannot show it again.
- **One owner, so no edit conflicts.** There is one person using the interface, so there is no locking and no "someone else changed this" handling: if the same page is open in two tabs, the last save wins.
  The one concurrency rule that stays is ADM-051 (two setups at once give one account), because that guards against an outsider racing the owner, not against a second user.
- **Messages in flight.** Rotating or disabling a key never touches messages already accepted; they are still sent.
- **Locked out.** If the owner loses the password or second factor, recovery is done outside the interface (a documented command or setting on the host), never through a
  "forgot password" email, because mailgate is the mail system and there must be no recovery path that anyone but the host's owner can reach.
- **Empty states.** A fresh install shows empty lists and a prompt to add the first site; the log and suppression pages show "nothing yet".

## Security and privacy notes

The admin interface is the most powerful door in mailgate (it can create keys and un-suppress addresses), so it is the most protected: network check first
(ADM-002), then password and second factor (ADM-004 to ADM-006), then a session with CSRF protection (ADM-007, ADM-008). It adds a place where the owner types a
password, so the proxy must serve it over TLS only and the cookie is Secure.

The weakest moment is the setup window: from the time the admin interface is enabled until the owner finishes setup, the setup page can be reached by anyone the network check lets in. It
does nothing without the setup code (ADM-056), which only someone who can read the host's logs has, but finish setup straight away and from a private network all the same. After a
host-side reset (ADM-055) the same window opens again, with a new code. The setup code in the log is the one place a secret is deliberately logged (see Decisions); it is random, in memory
only, and dead once setup is done (ADM-057).

What it stores: the owner's password hash, the second factor's secret, the audit log and (if site settings move to the database, see Open questions) site settings and key hashes.
What it deliberately never stores, logs or shows: plain keys after creation, passwords, one-time codes, message subjects and bodies.

## Configuration

- `Mailgate:Admin:Enabled`: default false (ADM-001).
- `Mailgate:Retention:ContentDays` (default 7) and `Mailgate:Retention:RowDays` (default 90): see ADM-061, ADM-062, ADM-064.
- `Mailgate:Sites` (config file or environment): becomes a one-time seed for an empty database (ADM-016) and is ignored afterwards. Provider order, quotas and credentials stay in configuration.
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
- **2026-12-05, owner sign-in: ASP.NET Core Identity with an authenticator-app code (TOTP), chosen by the owner** (recommended option). Checked against Microsoft's official documentation:
  Identity is the supported way to do this in ASP.NET Core. It provides the password hasher (PBKDF2), sign-in lockout (default 5 failed attempts, then 5 minutes, configurable),
  TOTP authenticator-app codes and recovery codes. The alternatives were cookie authentication without Identity (official, but password hashing and TOTP would be hand-written
  or third-party, and Microsoft's docs advise against hand-rolled password hashing) and passkeys (official in .NET 10, but they need JavaScript in the browser, which ADM-044
  forbids, and Microsoft's docs say passkeys are treated as a primary factor, not a second one; they could be added later). Consequences:
  - Mailgate uses Identity's core classes (users, password hashing, sign-in, TOTP) with its own few Razor Pages, not Identity's ready-made UI pages, which include registration and script sections (ADM-044).
  - Identity's tables are added to the Mailgate database through the EF Core store that Identity provides. The exact package and version are confirmed with the owner when it is added (CLAUDE.md rule 5).
  - Microsoft's QR-code guidance relies on a script or a third-party library, so setup shows the secret key as text instead (ADM-052). Authenticator apps accept a typed key.
  - Defaults are tightened: the 14-character password minimum (ADM-004) replaces Identity's default of 6, and lockout (ADM-006) is set explicitly rather than left to defaults.
- **2026-12-05, creating the owner account: a first-run setup page, chosen by the owner** (the recommendation was a one-off host command, which has no page for anyone to reach first).
  The risk of this choice is that whoever reaches the setup page first becomes the owner. It is limited by: the admin interface is off by default, so the owner turns it on on purpose
  (ADM-001); the setup page obeys the network check (ADM-051); it vanishes for good once an owner exists (ADM-050); and the account is not usable until a valid authenticator code is
  entered (ADM-052).
- **2026-12-05, where sites live: in the database, with the config file as a one-time seed, chosen by the owner** (the recommended option). Today sites are read from `config/mailgate.json`
  at startup and the file is mounted read-only (sites.md, operations.md), so any change means editing a file and restarting. The alternatives were keeping the file as the only source (the
  interface would only list sites and generate keys) and merging both (two places to look and a rule for clashing ids). Consequences, all made in the same commits as the code:
  - A Sites table (a new migration) and a small Core interface for reading and changing sites. `ApiKeyAuthenticator`, which today is built once from a fixed list, must read current sites.
    The existing rules (SIT-001 to SIT-005, ACS-011 to ACS-013) stay and are re-tested against the stored sites.
  - `sites.md` (SIT), `operations.md` (OPS), the example config, the smoke test and the deploy guide change: `Sites` in the file is optional and only seeds (ADM-016).
  - Messages already store only the site's id, with no link to the sites list, so history stays valid whatever happens to a site. That is why ids are permanent and sites are only ever
    disabled (ADM-017).
  - Sites are backed up with the database, and a site change is no longer visible in the config file. The audit log (ADM-040) is the record of changes.
  - Anyone who can write to the database can add a site key hash. They could already read and change the queue, so this is no new reach, but it is another reason to keep the database login private.
- **2026-12-05, recipients in the log: masked, with exact-match search, chosen by the owner** (the recommended option, after I changed my own earlier recommendation of "not at all": with no
  recipient and no search, the log could not answer "did the reset email to X go out?"). The page never displays a full address, yet typing a full address finds that person's messages
  (ADM-022, ADM-024). Partial search is excluded on purpose because it would let someone enumerate addresses.
- **2026-12-05, suppression entries can be added by hand: yes, chosen by the owner** (ADM-032), with reason Manual.
- **2026-12-05, retention: erase content after 7 days, delete the message after 90, chosen by the owner** (the recommended option; ADM-060 to ADM-065). Checked against the code: the Messages table
  stores the recipient, subject, HTML body and text body of every message and nothing deletes them, so reset and confirmation links sent by Identity sites would be kept for good. Consequences:
  - A message needs a recorded time at which it reached its final state (a new column and migration; existing finished messages are given their best known time).
  - A provider report that arrives after the row is gone still works: webhooks.md HOK-005 already suppresses the recipient even when no message matches.
  - An idempotency key stops matching once its message is deleted, which is harmless after 90 days.
  - Both periods are settings, so the owner can shorten or lengthen them.
- **2026-12-05, a setup code guards the first-run page: yes, chosen by the owner** (the recommended safeguard). Mailgate writes a one-time code to its log at startup and the setup page
  needs it (ADM-056, ADM-057), so only someone who can read the host's logs (`docker compose logs mailgate`) can become the owner, even if the page is reached by the wrong person.
  This is a deliberate, narrow exception to the rule of never logging secrets (CLAUDE.md rule 6): the code is random, lives in memory only, is logged once per start, is worthless
  once setup is done, and is the only way to hand a one-time secret to the host's owner without a file or an environment variable.

## Open questions

None. Every decision this spec needed is made (see Decisions). The next step is to review and accept the requirements, then write each one's failing test and replace its `manual` placeholder.

## Known limitations

- It is a draft: only the stored sites (ADM-015 to ADM-018, ADM-070) exist. Until the sites pages are built, a site is changed with SQL (deploy/README.md, "Change a site") and mailgate is restarted.
- One owner only: no roles, no extra users, no per-site logins.
- It does not edit provider order, quotas or credentials; those stay in configuration (restart needed).
- It cannot resend, cancel or edit a queued message.
- It does not show message content, and never shows a full recipient address (it can only find one you type in full).
- Cleaned-up messages cannot be recovered: after 7 days the content is gone, after 90 days the message is gone.

## Change log

- 2026-12-05: Initial draft (ADM-001 to ADM-043), with five open questions. No code yet.
- 2026-12-05: Built the stored sites (build step 1): a Sites table, the first-start seed from `Mailgate:Sites`, and a database-backed key check; their requirements now name real tests. Split ADM-014 (the interface action, still manual) from the new ADM-070 (a disabled key behaves like an unknown key), split ADM-018 from the new ADM-019 (refusing a bad edit), and added the field lengths to ADM-018.
- 2026-12-05: Last open questions settled: recipients masked with exact-match search (revised ADM-022, added ADM-024), manual suppression entries (ADM-032), retention of 7 days for content and 90 days for messages (ADM-060 to ADM-065, new Retention settings). No open questions remain.
- 2026-12-05: Where sites live decided: the database, with the config file as a one-time seed. Added ADM-015 to ADM-018, tightened ADM-012, updated Configuration; open question 2 closed.
- 2026-12-05: Setup code decided: the first-run page needs a one-time code written to the log (ADM-056, ADM-057); open question 6 closed.
- 2026-12-05: Owner sign-in decided: ASP.NET Core Identity with TOTP; owner account created on a first-run setup page (with the risk and safeguards recorded). Revised ADM-004 and ADM-005; added ADM-050 to ADM-055; added open question 6 (setup code).
- 2026-12-05: UI technology decided: server-rendered Razor Pages. Tightened ADM-008 and ADM-009, added ADM-044 (no JavaScript, no external resources), added the Decisions section.
