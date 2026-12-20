# Spec: Admin interface

Status: Implemented
ID prefix: ADM
Owner area: server-rendered pages (ASP.NET Core Razor Pages, see Decisions) in the mailgate process; sites, message-log and suppression reads and writes go through Mailgate.Core interfaces, so Core gains no framework dependency

## Purpose

Today the owner runs mailgate by editing `config/mailgate.json` and restarting, reading SQL tables to see what happened to a
message, and deleting rows to un-suppress an address. The admin interface is a small, private web interface for the one owner
to manage sites and their keys, see the message log, see how much of each provider's free quota is used, and manage the
suppression list. It is never used by sites and never reachable from the public internet.

> **Implemented.** Every decision this spec needed was made by the owner (see Decisions): UI technology, owner sign-in, owner account setup, where sites live,
> recipients in the log, manual suppression entries and retention. All requirements below have tests, except those marked `manual`.

## Requirements

Every requirement below cites `manual` as a placeholder. Test first: when a requirement is accepted, its failing test is
written and the line is changed to name that test class (the spec consistency test only accepts classes that exist).

### Access and sign-in

- **ADM-001** The admin interface MUST be on unless `Mailgate:Admin:Enabled` is false (default true, see Decisions, 2026-12-12). When off, no admin path MUST answer anything other than what an unknown path answers. — tests: AdminAccessTests
- **ADM-002** Every admin path MUST be subject to the same network check as the site API (ACS-001, ACS-005, ACS-006) and MUST NOT be reachable through the webhook paths' exemption. — tests: AdminAccessTests
- **ADM-003** Every admin page and action except sign-in MUST require a signed-in owner. An unauthenticated request MUST be sent to sign-in (pages) or refused with 401 (actions) and MUST reveal nothing about the data behind it. — tests: AdminAccessTests
- **ADM-004** There MUST be exactly one owner account. Apart from the one-time setup of ADM-050, there MUST be no way to register an account. Its password MUST be stored only as a salted slow hash, and a password shorter than 14 characters MUST be refused when it is set. — tests: AdminSetupTests, AdminSignInTests
- **ADM-005** Signing in MUST need the owner's name and password, and nothing else: there is no second factor (see Decisions, 2026-12-12). — tests: AdminSignInTests, AdminSetupTests
- **ADM-006** A wrong user name and a wrong password MUST give the same answer. Failed sign-ins MUST be limited by caller address and by account (temporary lockout) and MUST be logged with the caller's address and without the name or password that was typed. — tests: AdminSignInTests, AdminSetupTests, AttemptLimiterTests
- **ADM-007** The session cookie MUST be HttpOnly and SameSite=Strict, MUST be Secure whenever the request is HTTPS (every request except a plain-HTTP one that ADM-072 allows from this machine or a private network), MUST expire after a set idle time, and MUST be invalidated on sign-out. When the owner ticks "Keep me signed in", the cookie MUST be persistent (it survives closing the browser) and MUST expire after `Mailgate:Admin:RememberDays` (default 30) days without a request instead of the idle time; signing out MUST still end it at once. — tests: AdminSignInTests
- **ADM-072** The admin interface MUST be served over HTTPS, as the request reached the application (behind the trusted proxy, the scheme the proxy forwards), and over plain HTTP only to a loopback address, a local socket or, unless `Mailgate:Admin:AllowPlainHttpOnPrivateNetworks` is false (default true), a caller on a private network (the default networks of ACS-001). Any other plain-HTTP request MUST be refused with an empty 403 and a log line saying why. It MUST NOT fail with a server error. — tests: AdminAccessTests
- **ADM-073** While the admin interface is on, `GET /` MUST redirect to `/admin`, so the bare address opens the admin interface instead of an empty page. It MUST stay subject to the network check (ADM-002); with the admin interface off, `/` MUST answer like an unknown path. — tests: AdminAccessTests
- **ADM-074** The keys behind the session cookie and the form tokens MUST be stored in the database (Microsoft's Data Protection key store for Entity Framework Core), each encrypted with AES-256-GCM under `Mailgate:Secrets:Key` before it is stored, so the owner stays signed in through a restart. A stored key that cannot be decrypted (the secrets key changed) MUST NOT stop mailgate: new keys are made and the owner signs in again. — tests: SqlSignInKeyStoreTests, AdminSignInTests
- **ADM-008** Every state-changing admin action MUST be protected against cross-site request forgery, and a form post without a valid token MUST be refused. — tests: AdminSignInTests
- **ADM-009** Admin responses MUST keep the headers of ACS-009 (no-store, nosniff, no framing, no referrer). Their Content-Security-Policy MUST allow no script at all, and only same-origin styles, images and form submissions. — tests: AdminAccessTests

### Owner account setup

- **ADM-050** While the admin interface is enabled and no owner account exists, a setup page MUST let the first visitor create the owner account. Once an owner account exists, the setup page MUST NOT exist (it MUST answer like an unknown path) and no other path MUST create an account. — tests: AdminSetupTests
- **ADM-051** The setup page MUST be subject to the network check of ADM-002, and two setups at the same moment MUST end with exactly one owner account. — tests: AdminSetupTests, AdminAccessTests
- **ADM-056** When mailgate starts with the admin interface enabled and no owner account, it MUST generate a random one-time setup code of at least 128 bits, write it to the log once, and keep it in memory only (never in the database or a file). The setup page MUST refuse every setup that does not carry that code, and a restart before setup finishes MUST replace the code with a new one. — tests: AdminSetupTests, SetupCodeVaultTests
- **ADM-057** The setup code MUST be compared in constant time, wrong codes MUST be limited and logged like failed sign-ins (ADM-006) without the code that was typed, and once the owner account exists the code MUST stop working and MUST NOT be written to any log again. — tests: AdminSetupTests, SetupCodeVaultTests, AttemptLimiterTests
- **ADM-052** Setup MUST be a single step: the setup code, a name and the password (typed twice). A refused setup MUST create nothing. — tests: AdminSetupTests
- **ADM-053** Setup MUST NOT ask for or show an authenticator key or recovery codes, and the owner account MUST be usable for sign-in as soon as setup finishes. — tests: AdminSetupTests
- **ADM-054** Creating the owner account MUST be recorded in the audit log (ADM-040) with the caller's address. — tests: AdminSetupTests
- **ADM-055** Resetting the owner (after a lost password) MUST be possible only from the host, by a documented command or database action, and MUST NOT be possible from the interface or by email. After a reset nobody MUST be able to sign in until setup (ADM-050) has been completed again. — tests: AdminSetupTests

### Sites and keys

- **ADM-010** The sites page MUST list each site's id, name, From address (or "None" for a site seeded without one), default Reply-To, rate limit, bound networks, enabled state and when its key was last made. It MUST NOT show a key or a key hash. — tests: AdminSitesTests
- **ADM-011** Creating a site MUST validate its fields (id: 1 to 100 letters, digits, dots, dashes or underscores and not already used in any letter case, also not by a disabled site; name 1 to 200 characters without control characters; Reply-To empty or one plain address; From address required, one plain address; rate a whole number from 1 to 100000; at most 50 valid networks) by the rules of SIT-004, SIT-007, SIT-010 and ACS-013, generate a random 256-bit key, show that key exactly once, and store only its SHA-256 hash. The new key MUST work for the next request. — tests: SiteKeysTests, SiteFormValidatorTests, SiteAdminTests, SqlSiteStoreTests, AdminSitesTests
- **ADM-012** Editing a site's name, From address, Reply-To, rate limit or networks MUST take effect for the next request, without restarting mailgate (including a new rate limit for a site that was already sending). — tests: SiteAdminTests, AdminSitesTests
- **ADM-013** Rotating a site's key MUST need the owner to tick a confirmation, then show the new key exactly once and stop the old key from working at once. — tests: SiteAdminTests, AdminSitesTests
- **ADM-014** The site page MUST let the owner disable a site and enable it again, and disabling MUST keep the site's message history. — tests: SiteAdminTests, AdminSitesTests
- **ADM-070** A disabled site's key MUST behave like an unknown key (HTTP 401) while other sites keep working, and its id and key hash MUST stay taken. — tests: StoredSitesTests, SiteDirectoryTests, ApiKeyAuthenticatorTests
- **ADM-015** Sites MUST be stored in the database, and the database MUST be the only source of sites once the admin interface exists. — tests: StoredSitesTests, SqlSiteStoreTests
- **ADM-016** On start, when the database holds no sites and `Mailgate:Sites` (the config file) lists some, mailgate MUST import them once, keeping their key hashes so that no site needs a new key. After that the file's `Mailgate:Sites` MUST be ignored and a warning naming the setting MUST be logged at each start while it is still present. — tests: StoredSitesTests, SiteSeederTests, SqlSiteStoreTests
- **ADM-017** A site's id MUST NOT change after creation and MUST NOT be reused, even by a disabled site, because messages refer to it. A site MUST NOT be deleted, only disabled. — tests: SqlSiteStoreTests, SiteAdminTests, SiteFormValidatorTests
- **ADM-018** The rules of SIT-004 (unique ids, unique 64-hex key hashes, rate limit of at least 1), SIT-007 (field lengths) and ACS-013 (valid networks) MUST hold for every stored site: a site that breaks one MUST stop the load or the first-start import, naming the site, and nothing from an import MUST be stored. — tests: ApiKeyAuthenticatorTests, SiteRecordTests, SiteDirectoryTests, SiteSeederTests, StoredSitesTests
- **ADM-019** An edit made in the interface that breaks one of those rules MUST be refused with a message naming the field, and MUST change nothing (no change, no audit entry). — tests: SiteFormValidatorTests, SiteAdminTests, AdminSitesTests

### Message log and provider usage

- **ADM-020** The message log MUST list messages newest first, in pages, each with id, site, status, attempts, provider, created time, sent time, delivery state, delivery detail and last error. — tests: SqlMessageLogTests, AdminMessagesTests
- **ADM-021** The log MUST be filterable by site, status, delivery state, date range, and to tests only or no tests (provider-setup.md PRV-025). — tests: SqlMessageLogTests, AdminMessagesTests
- **ADM-022** The log MUST NOT show any message body or subject. It MUST show a recipient only masked: the first character of the part before the `@`, then `***`, then the domain in full (`a***@example.com`). — tests: RecipientMaskTests, MessageLogEntryTests, SqlMessageLogTests, AdminMessagesTests
- **ADM-024** The log MUST be searchable by recipient only with a full address, matched exactly after trimming and ignoring case (as SUP-001). It MUST NOT offer partial, prefix or wildcard recipient search, which would let someone list addresses by guessing. — tests: SqlMessageLogTests, AdminMessagesTests
- **ADM-075** The message log MUST offer "Send again" on each Failed message that is not a test and whose content is still stored, and MUST say "Content erased" on a Failed message whose content was erased. Sending again MUST put the message back in the queue (queue.md QUE-031), MUST be recorded in the audit log as `message.requeued` with the message id as target, and MUST return to the same filtered list saying it was done. A message that cannot be sent again (unknown, not Failed, a test, content erased) MUST change nothing, MUST make no audit entry and MUST say so. — tests: MessageRequeueAdminTests, AdminMessagesTests
- **ADM-076** When the log is filtered to Failed messages, it MUST offer to send again every failed message that matches the filters, at most 500 at a time (QUE-032), and only with a ticked confirmation; without it nothing MUST change. It MUST be recorded once in the audit log as `message.requeued-bulk`, with the number put back as target, and MUST say how many were put back. A plain POST to the log, with no action, MUST still answer 405. — tests: MessageRequeueAdminTests, AdminMessagesTests
- **ADM-077** For a message with several recipients or with files, the log MUST show the first recipient masked as ADM-022 says, how many more recipients there are, and how many files; it MUST NOT show the other addresses or any file name. — tests: SqlMessageLogTests, AdminMessagesTests
- **ADM-079** The admin interface MUST serve its mark (an `m` whose strokes form an envelope, under a gate bar, on a teal tile) at `/admin/favicon.svg` as `image/svg+xml` without signing in, from a file embedded in the build, with no script and nothing from another host; the network check and the admin switch apply to it as to every admin path (ADM-001, ADM-002). Every admin page MUST link it as its icon, and the brand on every page MUST show it beside the name. — tests: AdminAccessTests
- **ADM-078** The recipient search of ADM-024 MUST also find a message by any of its other recipients, CC and BCC included, with the same exact match. — tests: SqlMessageLogTests
- **ADM-023** A providers page MUST show, per provider in priority order, the messages sent in the current quota window, its limit, its window end, and whether it is marked exhausted and until when. Viewing it MUST change nothing; setting providers up on it is specified in provider-setup.md (PRV). — tests: ProviderOverviewTests, AdminProvidersTests

### Suppression list

- **ADM-030** The suppression page MUST list entries with address, reason, source and time, newest first, in pages, and MUST allow searching by address. — tests: SqlSuppressionListTests, AdminSuppressionTests
- **ADM-031** Removing an entry MUST need an explicit confirmation naming the address, MUST take effect for the next send, and MUST be recorded in the audit log. — tests: SuppressionAdminTests, SqlSuppressionListTests, AdminSuppressionTests
- **ADM-032** Adding an entry by hand MUST validate the address by the rules API-004 applies to `to`, MUST record the reason Manual and the source admin, MUST keep an existing entry unchanged (SUP-003), and MUST be recorded in the audit log. — tests: SuppressionAdminTests, AdminSuppressionTests

### Retention

Stored messages hold the recipient, subject and full bodies (which can include password-reset and confirmation links), so a job erases and then deletes them. These requirements are
queue behaviour that the admin work introduced; they stay here with their IDs, and queue.md has the matching storage requirement (QUE-030, the time a message finished). The job counts from that time.

- **ADM-060** A background job MUST clean up stored messages once at start and then at least once a day. — tests: RetentionLoopTests, RetentionTests
- **ADM-061** For a message that has reached a final state (Sent, Failed or Suppressed), the job MUST blank its subject, HTML body and text body once `ContentDays` (default 7) have passed since it reached that state. The recipient, status, provider and delivery information MUST be kept. — tests: RetentionTests, SqlMessageRetentionTests
- **ADM-062** The job MUST delete the whole message once `RowDays` (default 90) have passed since it reached its final state. — tests: RetentionTests, SqlMessageRetentionTests
- **ADM-063** The job MUST NOT change or delete a message that is Queued or Sending, whatever its age. — tests: RetentionTests, SqlMessageRetentionTests
- **ADM-064** `Mailgate:Retention:ContentDays` and `Mailgate:Retention:RowDays` MUST each be at least 1, and `RowDays` MUST NOT be less than `ContentDays`; otherwise startup MUST fail with a message naming the setting. — tests: RetentionTests
- **ADM-065** The job MUST log only how many messages it blanked and deleted, never a recipient, subject or body. — tests: RetentionTests

### Audit and safety

- **ADM-040** Every change to a site (created, edited, key rotated, disabled, enabled) MUST be recorded in the audit log with time, action, target (the site id) and caller address, and nothing when the change was refused or did nothing. The record MUST NOT contain a key, a hash, a password, a code or message content. Suppression changes are audited by ADM-031 and ADM-032. — tests: SiteAdminTests, AdminSitesTests
- **ADM-071** Every sign-in, failed sign-in, sign-out, failed setup attempt and the creation of the owner account MUST be recorded in the audit log with time, action and caller address (and the owner's name when it succeeded). The record and the log MUST NOT contain the name, password or code typed into a failed attempt, or any key, hash or message content. An entry MUST be cut to its column sizes and have control characters removed. — tests: AdminSignInTests, AdminSetupTests, SqlAuditLogTests, AuditEntryTests
- **ADM-041** The audit log MUST be viewable in the admin interface and MUST NOT be editable or deletable from it. — tests: AdminSignInTests
- **ADM-042** All admin input MUST be validated on the server and all output MUST be encoded for where it is shown. — tests: AdminMessagesTests, AdminSuppressionTests, AdminSitesTests, AdminSetupTests, AdminSignInTests
- **ADM-043** Enabling the admin interface MUST NOT change the behaviour of `/v1/*`, `/webhooks/*` or `/healthz`. — tests: AdminAccessTests
- **ADM-044** Every admin page and action MUST work with JavaScript disabled, and no admin page MUST load any script, font or other resource from another host. — tests: AdminAccessTests, AdminSetupTests

## Behaviour and edge cases

- **Where it is served.** Under its own path prefix (for example `/admin`), so the proxy can keep it off the public webhook host. The deployment guide
  already publishes only `/webhooks/` to the internet, so the admin interface is private by that rule as well as by ADM-002.
- **Keys are shown once.** After creating a site or rotating its key the page shows the key a single time with a warning. Mailgate keeps only the hash and cannot show it again.
- **Sign-in is one step.** The name and the password are sent together, so every kind of failure (unknown name, wrong password, locked account, blocked address) gets the same answer. The sign-in page never echoes the name or password back.
- **Setup is one step.** The setup code, a name and the password make the owner account, which can sign in at once. The page then points to sign-in.
- **Sites pages.** The list, "New site" and one page per site (settings, a new key behind a confirmation, disable and enable). A key is shown in the one response that makes it and on no other page. Each change reloads the key check at once, so it applies to the next request; the per-site rate limiter is keyed by site id and rate, so a new rate also takes effect at once. The last save wins (one owner).
- **HTTPS, or plain HTTP on the LAN.** A password is typed on these pages. Behind a TLS proxy mailgate sees the forwarded scheme from the proxy it trusts (`TRUSTED_PROXIES`). Without one, the owner reaches the pages at the Docker host's LAN address over plain HTTP, which ADM-072 allows from private networks only; a plain-HTTP request from a public address gets a 403 and a log line. Cookies are then not Secure (they follow the request's scheme). The smoke test once showed a 500 here: ASP.NET Core refuses to issue a form token for a Secure cookie on a plain-HTTP request, which is why the cookies follow the scheme.
- **Signing out** changes the account's security stamp, which ends every copy of the session cookie at once, and is checked on every request.
- **One owner, so no edit conflicts.** There is one person using the interface, so there is no locking and no "someone else changed this" handling: if the same page is open in two tabs, the last save wins.
  The one concurrency rule that stays is ADM-051 (two setups at once give one account), because that guards against an outsider racing the owner, not against a second user.
- **Messages in flight.** Rotating or disabling a key never touches messages already accepted; they are still sent.
- **Locked out.** If the owner loses the password, recovery is done outside the interface (a documented command or setting on the host), never through a
  "forgot password" email, because mailgate is the mail system and there must be no recovery path that anyone but the host's owner can reach.
- **Empty states.** A fresh install shows empty lists and a prompt to add the first site; the log and suppression pages show "nothing yet".

## Security and privacy notes

The admin interface is the most powerful door in mailgate (it can create keys and un-suppress addresses), so it is the most protected: network check first
(ADM-002), then the password (ADM-004 to ADM-006), then a session with CSRF protection (ADM-007, ADM-008). It adds a place where the owner types a
password. Over HTTPS the cookie is Secure; over plain HTTP on a private network (ADM-072, the owner's choice of 2026-12-12) the password and the session cookie cross the LAN unencrypted, so anyone who can watch that network can take them. Switch it off with `Mailgate:Admin:AllowPlainHttpOnPrivateNetworks=false` once a TLS proxy is in front.

The weakest moment is the setup window: from the time the admin interface is enabled until the owner finishes setup, the setup page can be reached by anyone the network check lets in. It
does nothing without the setup code (ADM-056), which only someone who can read the host's logs has, but finish setup straight away and from a private network all the same. After a
host-side reset (ADM-055) the same window opens again, with a new code. The setup code in the log is the one place a secret is deliberately logged (see Decisions); it is random, in memory
only, and dead once setup is done (ADM-057).

What it stores: the owner's password hash, the audit log, the sites with their key hashes, and the providers with their keys encrypted (provider-setup.md).
What it deliberately never stores, logs or shows: plain keys after creation, passwords, the setup code (except the one log line of ADM-056), message subjects and bodies.

## Configuration

- `Mailgate:Admin:Enabled`: default true (ADM-001). In Docker, `ADMIN_ENABLED` in `.env`.
- `Mailgate:Admin:AllowPlainHttpOnPrivateNetworks`: default true (ADM-072).
- `Mailgate:Admin:SessionIdleMinutes` (default 20): a session ends after this long without a request (ADM-007).
- `Mailgate:Admin:RememberDays` (default 30): with "Keep me signed in", a session ends after this many days without a request (ADM-007).
- `Mailgate:Admin:MaxFailedSignIns` (default 5) and `Mailgate:Admin:LockoutMinutes` (default 15): this many wrong passwords in a row lock the account for that long (ADM-006).
- `Mailgate:Admin:MaxFailuresPerAddress` (default 10) and `Mailgate:Admin:FailureWindowMinutes` (default 15): a caller address with this many failures (sign-in or setup) inside the window is refused until the window passes (ADM-006, ADM-057).
- A number below 1 in any of these stops the start, naming the setting. The admin pages also have their own allowance of 120 requests per minute per address.
- `Mailgate:Retention:ContentDays` (default 7) and `Mailgate:Retention:RowDays` (default 90): see ADM-061, ADM-062, ADM-064.
- `Mailgate:Sites` (config file or environment): becomes a one-time seed for an empty database (ADM-016) and is ignored afterwards. Providers are set up on the Providers page (provider-setup.md).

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
  - Identity's tables are added to the Mailgate database through the EF Core store that Identity provides. The package is `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.15 (Microsoft, MIT licence), confirmed by the owner on 2026-12-05; the existing EF Core packages moved from 10.0.14 to 10.0.15 with it. It uses the roleless `IdentityUserContext`, so only the users, claims, logins and tokens tables are added (plus the audit table).
  - Microsoft's QR-code guidance relies on a script or a third-party library, so setup shows the secret key as text instead (ADM-052). Authenticator apps accept a typed key.
  - Defaults are tightened: the 14-character password minimum (ADM-004) replaces Identity's default of 6, and lockout (ADM-006) is set explicitly rather than left to defaults.
- **2026-12-12, no second factor: the owner signs in with name and password only, chosen by the owner** (this replaces the authenticator-app code of the 2026-12-05 decision above).
  The admin interface is only for the owner and only reachable from the owner's own networks over HTTPS (ADM-002, ADM-072), and the owner judged the authenticator step not worth it there.
  What still protects it: the network check, HTTPS, a 14-character minimum password stored as a slow hash (ADM-004), the account lockout and the per-address limit (ADM-006), the one-time
  setup code (ADM-056), CSRF protection and short sessions. The risk accepted: anyone on an allowed network who learns or guesses the password can sign in. Identity is still used for the
  password hash, lockout and sign-in; its token providers (authenticator codes, recovery codes) are no longer registered. Owner accounts made before this change keep their stored authenticator
  key in the database, unused; a host-side reset (ADM-055) removes it.
- **2026-12-05, creating the owner account: a first-run setup page, chosen by the owner** (the recommendation was a one-off host command, which has no page for anyone to reach first).
  The risk of this choice is that whoever reaches the setup page first becomes the owner. It is limited by: the admin interface is off by default, so the owner turns it on on purpose
  (ADM-001); the setup page obeys the network check (ADM-051); it vanishes for good once an owner exists (ADM-050); and it needs the one-time setup code from the log (ADM-056).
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

## Decisions (continued)

- **2026-12-12, on by default and plain HTTP on the LAN, chosen by the owner.** Mailgate runs as an internal tool on the owner's Docker host, reached at its LAN address with no TLS proxy, and providers are now set up in the interface, so it must be reachable from the first start. The recommendation was a private HTTPS name; the owner chose plain HTTP on the LAN and accepted that the password crosses the LAN unencrypted. Still protecting it: the network check, the setup code, the password, CSRF and the audit log.

## Open questions

None. Every decision this spec needed is made (see Decisions). The next step is to review and accept the requirements, then write each one's failing test and replace its `manual` placeholder.

## Known limitations

- SQL on the `Sites` table (deploy/README.md) remains as a fallback, but it needs a restart because the database is only read at start and after a change made in the interface.
- Changing `Mailgate:Secrets:Key` makes the stored sign-in keys unreadable, so the owner signs in again (ADM-074).
- Sign-in is by password only (no second factor): a password known to someone on an allowed network is enough. See Decisions, 2026-12-12.
- Failure counts per address are held in memory, so a restart forgets them; the account lockout is kept in the database.
- One owner only: no roles, no extra users, no per-site logins.
- It cannot resend, cancel or edit a queued message.
- It does not show message content, and never shows a full recipient address in the message log (it can only find one you type in full). The suppression list and the audit log do show the full address of an entry, because that is what they are about.
- The message log lists only messages that still exist: a message disappears from the log (and its status from the API, which then answers 404) after `RowDays` (90).
- The job counts from the time a message reached its final state. Messages that finished before the job existed were given that time from their sent or created time when the database was upgraded, so the first run may erase or delete old ones at once. Delivery reports that arrive after a message is deleted find nothing and are ignored.
- The job deletes in single statements, which is fine for the volume a few sites produce; a very large backlog would make the first run slow.
- Cleaned-up messages cannot be recovered: after 7 days the content is gone, after 90 days the message is gone.

## Change log

- 2026-12-19: New ADM-079, at the owner's request: a favicon and brand mark (the owner chose the `m` monogram among three drawn options), served by mailgate itself.
- 2026-12-18: New ADM-077 and ADM-078: the message log counts recipients and files and finds a message by any recipient.
- 2026-12-18: New ADM-075 and ADM-076, at the owner's request: failed messages can be sent again from the message log, one at a time or all that match the filters.
- 2026-12-18: ADM-021 also filters test messages (provider-setup.md PRV-025).
- 2026-12-13: At the owner's request: "Keep me signed in" (ADM-007 extended, new setting `Mailgate:Admin:RememberDays`) and sign-in keys stored encrypted in the database so a restart no longer signs the owner out (new ADM-074; the owner approved the Microsoft.AspNetCore.DataProtection.EntityFrameworkCore package).
- 2026-12-13: ADM-010 shows "None" for a site without a From address and ADM-011 requires it, at the owner's request (sites.md SIT-010; no shared From address).
- 2026-12-12: Sites have an optional From address (sites.md SIT-010): ADM-010 lists it, ADM-011 validates it, ADM-012 lets the owner edit it.
- 2026-12-12: Added ADM-073: the bare address (`/`) redirects to `/admin`. The owner opened `http://<host>:8090` and saw an empty 404.
- 2026-12-12: At the owner's request the admin interface is on by default (ADM-001) and serves plain HTTP to private networks (ADM-072, ADM-007 reworded, new setting `Mailgate:Admin:AllowPlainHttpOnPrivateNetworks`), because mailgate is deployed without a TLS proxy and is reached at the Docker host's LAN address. The Providers page now also sets providers up (ADM-023 reworded; the new requirements are in provider-setup.md).
- 2026-12-12: Removed the second factor at the owner's request (see Decisions): sign-in is name and password, setup is one step with no authenticator key or recovery codes. Reworded ADM-005, ADM-006, ADM-052, ADM-053 (now: setup shows no key or codes) and ADM-055. Unknown setup actions now answer like the page itself (404 once an owner exists).
- 2026-12-12: Restyled the admin pages (no requirement changed). One embedded style sheet (`Admin/admin.css`), still self-served with no script, web font or outside resource (ADM-044):
  a sidebar with the current section marked, light and dark themes from the system setting, status shown as text badges (never by colour alone), a native meter for each provider's quota, labelled
  fields with hints, a shared error list naming each field, and plain counts ("1 message", "3 addresses"). The message log shows attempts as "N failed tries" under the status when there were any, the
  sent time under the created time, and the first block of the id (the full id is in the row and its tooltip).
- 2026-12-05: Built the retention job (build step 5): a `FinishedAt` column on messages (migration `MessageFinishedAt`, which fills it for messages that had already finished), `RetentionJob`, `RetentionLoop` and `RetentionHostedService`, the SQL clean-up, and the `Mailgate:Retention` settings with validation at start. ADM-060 to ADM-065 now name real tests; added QUE-030 to queue.md. The job deletes first and blanks second, retries a failed run after an hour, and logs counts only. All of this spec is now built.
- 2026-12-05: Built the message log, the providers page and the suppression pages (build step 4): `IMessageLog`, `ProviderOverview`, `ISuppressionStore` and `SuppressionAdmin` in Core, `SqlMessageLog` and the suppression list's browse, search and remove in SQL Server, and the pages `/admin/messages`, `/admin/providers`, `/admin/suppressions` and `/admin/suppressions/remove`. ADM-020 to ADM-024, ADM-030 to ADM-032 and ADM-042 now name real tests. Details settled while building: a date filter is a whole UTC day and the end date is included; a recipient search that is not a complete address lists nothing and says so; a wildcard in a complete-looking address is only a character; a provider whose allowance is used up counts as out of quota until its window ends; the suppression search is a partial, case-insensitive match (the full addresses are on that page anyway); removing needs a ticked confirmation naming the address; the audit entries `suppression.added` and `suppression.removed` hold the address as their target.
- 2026-12-05: Initial draft (ADM-001 to ADM-043), with five open questions. No code yet.
- 2026-12-05: Built the sites pages (build step 3): list, create, edit, new key, disable and enable, with the Core `SiteAdmin`, `SiteFormValidator` and `SiteKeys`, and the store methods in SQL Server. ADM-010 to ADM-014, ADM-017, ADM-019 and ADM-040 now name real tests; ADM-011 and ADM-013 spelled out (id rule, 50 networks, rate 1 to 100000, confirmation before a new key); ADM-040 narrowed to site changes. Fixed the site rate limiter so a changed rate applies to the next request.
- 2026-12-05: Added ADM-072 (HTTPS only, refused cleanly otherwise) after the smoke test showed a 500 over plain HTTP in the container; ADM-007 reworded to match.
- 2026-12-05: Built the owner account, sign-in and setup (build step 2): Identity with TOTP and recovery codes, the first-run page guarded by the setup code, sessions, CSRF, the admin content security policy, the audit log and its page, per-address and per-account failure limits. ADM-001 to ADM-009, ADM-041, ADM-043, ADM-044 and ADM-050 to ADM-057 now name real tests. ADM-040 narrowed to site and suppression actions; sign-in events moved to the new ADM-071. New `Mailgate:Admin` settings.
- 2026-12-05: Built the stored sites (build step 1): a Sites table, the first-start seed from `Mailgate:Sites`, and a database-backed key check; their requirements now name real tests. Split ADM-014 (the interface action, still manual) from the new ADM-070 (a disabled key behaves like an unknown key), split ADM-018 from the new ADM-019 (refusing a bad edit), and added the field lengths to ADM-018.
- 2026-12-05: Last open questions settled: recipients masked with exact-match search (revised ADM-022, added ADM-024), manual suppression entries (ADM-032), retention of 7 days for content and 90 days for messages (ADM-060 to ADM-065, new Retention settings). No open questions remain.
- 2026-12-05: Where sites live decided: the database, with the config file as a one-time seed. Added ADM-015 to ADM-018, tightened ADM-012, updated Configuration; open question 2 closed.
- 2026-12-05: Setup code decided: the first-run page needs a one-time code written to the log (ADM-056, ADM-057); open question 6 closed.
- 2026-12-05: Owner sign-in decided: ASP.NET Core Identity with TOTP; owner account created on a first-run setup page (with the risk and safeguards recorded). Revised ADM-004 and ADM-005; added ADM-050 to ADM-055; added open question 6 (setup code).
- 2026-12-05: UI technology decided: server-rendered Razor Pages. Tightened ADM-008 and ADM-009, added ADM-044 (no JavaScript, no external resources), added the Decisions section.
