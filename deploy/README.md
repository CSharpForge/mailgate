# Deploying mailgate

mailgate runs as one container next to your other apps on the Docker host, with its database on your SQL Server. Your sites and you (the
admin interface) reach it on the LAN; Nginx Proxy Manager (NPM) in front is optional, and needed only for HTTPS or for provider webhooks from the internet. This guide is the whole procedure. Nothing in this repository deploys anything by itself.

> **The maintainer's own server** does not build from source: GitHub Actions (`.github/workflows/image.yml`) builds
> `ghcr.io/csharpforge/mailgate:<commit>` on every push to `main`, and `./deploy.sh` (the shared
> [app-deploy](https://github.com/CSharpForge/app-deploy) script) runs it with `deploy/compose.yml` and `deploy/app.conf`
> (`./deploy.sh --status`, `--rollback`). Everyone else can follow the steps below.

> **Who can reach it.** The site API (`/v1/*`) is for your own sites only: keep it on the private network (LAN or VPN), and bind each site's key to that site's address.
> Only `/webhooks/*` has to be reachable from the internet, because the email providers call it, and each call must carry the provider's secret or signature.
> Details and tests: [docs/specs/access.md](../docs/specs/access.md).

## 0. Try it first (any machine with Docker)

```bash
./deploy/smoke-test.sh
```

It builds the image, starts it with a throwaway database, checks 25 things (works, locked down, hardened container) and removes everything.

## 1. The database

On your SQL Server create an empty database and a login that owns it (mailgate creates its own tables when it starts):

```sql
CREATE DATABASE Mailgate;
CREATE LOGIN mailgate WITH PASSWORD = '<a long random password>';
USE Mailgate;
CREATE USER mailgate FOR LOGIN mailgate;
ALTER ROLE db_owner ADD MEMBER mailgate;
```

## 2. Configuration

Two places, by what they hold:

| File | Holds | Secret? |
|---|---|---|
| `.env` (copy `.env.example`) | database connection, `MAILGATE_SECRETS_KEY`, the address to publish on, optional proxy address | **yes**, never commit it |
| `config/mailgate.json` (optional, copy `deploy/mailgate.example.json`) | sites for the **first start only** (key hashes and networks) | no (hashes only) |

1. **Secrets key.** `MAILGATE_SECRETS_KEY=$(openssl rand -hex 32)`. It encrypts the provider keys you will enter in the admin interface. Keep a copy
   somewhere safe: without it the stored provider keys cannot be read and must be entered again.
2. **Where it listens.** `MAILGATE_BIND=<docker host LAN address>:8090`, so your sites and your browser on the LAN can reach it.
3. **Sites** (optional here; you can create them in the admin interface instead). For each site make a key and its hash. Give the site the key, put only the hash in `config/mailgate.json`. Mailgate stores these sites in its database on the **first start** and
   ignores the `Sites` list from then on (it logs a warning while the list is still there, and you can delete it). To change a site later, see "Change a site" below:
   ```bash
   key=$(openssl rand -hex 32); echo "key:  $key"; printf %s "$key" | sha256sum
   ```
   Add `"AllowedNetworks": ["<the site's server address>"]` to the site, so the key is useless from anywhere else.

Providers are **not** in either file: you add them in the admin interface after the first start (step 3). Each site needs its own From address.

## 3. Start it, then set up providers

```bash
docker compose up -d --build
docker compose ps          # mailgate should become "healthy"
docker compose logs mailgate | grep "setup code"
```

It refuses to start, naming the setting, if something required is missing or invalid (database, secrets key, networks). With no provider yet it starts
anyway and logs that mail waits in the queue until one is added.

1. Open `http://<docker host LAN address>:8090/admin/setup`, enter the setup code from the log, and choose a name and a password of at least 14 characters.
2. Sign in. Each site sends from its own **From address**, set on the **Sites** page (there is no shared one); its domain is verified at
   the providers on the **Domains** page (step 4).
3. **Add a provider**: pick one, paste its API key, check the free quota (pre-filled from its pricing page) and, if you will receive its webhooks, its webhook secret.
   Add more in the order you want them used; Up and Down change the order. Mail that was waiting is sent within a minute.
   If a provider has verified only some of your domains, list them under **Sending domains**: only sites whose From address is on one of them
   send through it (a provider with none listed sends for any domain). Mail for a domain no provider may send for waits in the queue.
4. **Set up the sending domains** on the **Domains** page. Optionally save a Cloudflare API token there (Cloudflare: My Profile, API Tokens,
   template "Edit zone DNS", limited to your sites' zones). For Resend, AhaSend, Maileroo and Emailit first add their **domain setup key** on
   the provider's page (a full-access key, a key with the domains scopes, an account API key, a Full Access key); Brevo and Mailjet use
   their sending key. Open a domain, press **Add at every provider**, read the DNS
   records it shows, tick the box and apply them (or add them by hand without a token), then **Check verification** until every provider says
   Verified.

## 4. Optional: put it behind Nginx Proxy Manager

Only needed for HTTPS, or so providers can deliver webhooks (bounce tracking) from the internet. mailgate listens on plain HTTP; NPM adds TLS. Two proxy hosts are recommended so the public one can only reach the webhook path:

1. **Private host for your sites**, for example `mail.<your domain>` (a name that resolves only inside your network, or a public name whose NPM *Access List* allows
   only your LAN). Forward to `http://<docker host LAN address>:8090` (set `MAILGATE_BIND=<docker host LAN address>:8090` in `.env`). Do not publish it to the internet.
2. **Public host for the providers**, for example `hooks.<your domain>`, forwarding to the same address, with this under *Advanced* so that **only** the webhook path gets through:
   ```nginx
   location = / { return 404; }
   location /webhooks/ {
       proxy_pass http://<docker host LAN address>:8090;
       proxy_set_header Host $host;
       proxy_set_header X-Forwarded-For $remote_addr;   # replace any chain a caller sent: mailgate refuses longer chains
       proxy_set_header X-Forwarded-Proto $scheme;
   }
   location / { return 404; }
   ```
   (This snippet is written from nginx's documentation and was not run on your NPM; check it with a request after applying it, see step 6.)
3. **Tell mailgate who the proxy is.** The first request through NPM is refused (403) because mailgate does not yet trust NPM. The log line names the address:
   ```bash
   docker compose logs mailgate | grep "Access refused"
   # Access refused: a forwarding header from a sender that is not a trusted proxy (caller 172.18.0.5)
   ```
   Put that address (or its network, for example `172.18.0.0/16`) in `TRUSTED_PROXIES` in `.env` and run `docker compose up -d`.

DNS and certificates for the hostnames are created the usual way (tell me the exact record before it is added, per your rules). Webhook URLs to give each provider: `https://hooks.<your domain>/webhooks/brevo`, `/mailjet`, `/resend`, `/ahasend`, `/maileroo`, `/emailit`, `/zeptomail`
(setup details per provider: the README's "Webhooks and suppression").

## 5. Point a site at it

In the site: `Mailgate__BaseAddress=https://mail.<your domain>/` and `Mailgate__ApiKey=<that site's key>` (README: "Connecting a site").
The site's server must be inside `AllowedNetworks` (or the default private ranges) and, if you bound the key, in that site's `AllowedNetworks`.

## 6. Check that it is locked

From a machine **outside** your network (a phone on mobile data is enough):

- `https://mail.<your domain>/v1/emails/00000000-0000-0000-0000-000000000000` must not answer (no page, or 403): the private host is not reachable from outside.
- `https://hooks.<your domain>/v1/emails/00000000-0000-0000-0000-000000000000` must answer **404** (only `/webhooks/` is forwarded).
- `https://hooks.<your domain>/webhooks/brevo` with no secret must answer **401** (or 404 if that provider has no secret).

## Everyday

| Task | How |
|---|---|
| Update | `git pull && docker compose up -d --build` |
| Logs | `docker compose logs -f mailgate` |
| Change a setting (not a site or provider) | edit `.env`, then `docker compose up -d` |
| Add, change or reorder providers | the admin interface's **Providers** page (no restart) |
| Verify a sending domain at the providers | the admin interface's **Domains** page (adds the DNS records in Cloudflare after you confirm) |
| Add, change, rotate or disable a site | see "Change a site" below, then `docker compose restart mailgate` |
| Let a suppressed address be mailed again | the admin interface's **Suppression** page, or `DELETE FROM Suppressions WHERE Address = 'user@example.com'` |
| Back up | back up the `Mailgate` database like your others, and keep `MAILGATE_SECRETS_KEY` safe; the container itself holds nothing |
| Stop receiving | `docker compose down` (queued messages stay in the database) |

## First start: the admin interface

The admin interface is on by default (set `ADMIN_ENABLED=false` to remove it), and it is only for you: it answers only callers on your private networks (like `/v1/*`), so keep it on the private proxy host, never on the public `hooks.` host.
Right now it has sign-in, the audit log, the **Sites** pages (create a site, change its settings, make a new key, disable it), **Messages** (what happened to each message; recipients are masked, subjects and bodies never shown; find one person's messages by typing their complete address), **Providers** (how much of each free quota is used and until when a provider is out of quota) and **Suppression** (search the list, add an address, remove one). Mailgate also cleans up after itself: a message's subject and bodies are erased 7 days after it finishes (sent, failed or suppressed) and the whole message is deleted after 90 days. Change that with `Mailgate__Retention__ContentDays` and `Mailgate__Retention__RowDays` (the second must not be smaller than the first). The first start after an upgrade may clean up older messages at once. Every sending domain's DNS is checked two minutes after start and then once a day (Domains page; new problems are alerted). It asks Cloudflare's public resolver (`cloudflare-dns.com`, HTTPS) for the domain's SPF, DMARC and provider records. Change the interval with `Mailgate__DomainHealth__IntervalHours` or switch the timed check off with `Mailgate__DomainHealth__Enabled=false`.

1. Start mailgate (`docker compose up -d`).
2. Read the one-time setup code from the log. It is random, changes every time mailgate starts, and stops working once setup is done:
   ```bash
   docker compose logs mailgate | grep "setup code"
   ```
3. Open `http://<docker host LAN address>:8090/admin/setup` (plain HTTP is served to private networks only; behind a TLS proxy use its HTTPS name and set `ADMIN_PLAIN_HTTP_ON_PRIVATE_NETWORKS=false`), enter the code, and choose a name and a password of at least 14 characters. That is the whole setup: sign in with that name and password.
4. Do it straight away: until setup is finished, the setup page is open to anyone your network rules let in (it needs the setup code, which only the host's log has).

Sessions end after 20 minutes without a request, or after 30 days with "Keep me signed in" (`Mailgate__Admin__RememberDays`). They survive a restart: the keys behind the cookies are stored in the database, encrypted with `MAILGATE_SECRETS_KEY`. Five wrong sign-ins lock the account for 15 minutes; the settings under
`Mailgate:Admin` are listed in docs/specs/admin.md.

## Reset the owner

Lost the password? Resetting is done on the host, never through the interface or by email. Remove the owner and restart; the setup page then
comes back with a new code in the log, and nobody can sign in until setup is finished again:

```sql
DELETE FROM AspNetUsers;
```

```bash
docker compose restart mailgate
docker compose logs mailgate | grep "setup code"
```

## Change a site

The normal way is the admin interface: **Sites** lists them, "New site" makes one and shows its key once, and a site's page changes its settings, makes a new key (the old one stops at once) or disables it. Changes apply to the next request, with no restart.

The SQL below is a fallback (for example when you cannot sign in). Sites live in the `Sites` table of the Mailgate database and are loaded when mailgate starts, so after a change made with SQL, restart:

```sql
-- Add a site. The hash is the 64 characters printed by: printf %s "$key" | sha256sum   (lower case)
-- AllowedNetworks: comma separated addresses or ranges the key works from, or '' for anywhere the global rules allow.
INSERT INTO Sites (Id, DisplayName, ReplyTo, ApiKeySha256, RatePerMinute, AllowedNetworks, Enabled, CreatedAt, KeyCreatedAt)
VALUES ('my-site', 'My Site', 'owner@example.com', '<64 hex characters>', 60, '192.168.0.50', 1, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET());

-- Rotate a key (then give the site the new key in its Mailgate__ApiKey)
UPDATE Sites SET ApiKeySha256 = '<new 64 hex characters>', KeyCreatedAt = SYSDATETIMEOFFSET() WHERE Id = 'my-site';

-- Disable a site (its key then behaves like an unknown key); set back to 1 to enable it again
UPDATE Sites SET Enabled = 0 WHERE Id = 'my-site';
```

```bash
docker compose restart mailgate
```

Never delete a row: messages refer to the site's id. A site id or key hash that is already taken is refused by the database, and a row that breaks a rule (a bad network, a rate below 1) stops mailgate from
starting with a message naming the site.

## If it will not start or is unhealthy

| Symptom | Cause |
|---|---|
| `required variable ... is missing` from compose | a required value is missing in `.env` |
| `Mailgate:Secrets:Key must be set` | `MAILGATE_SECRETS_KEY` is missing or not 64 hex characters |
| healthy, but messages stay queued with "Waiting for a provider" | no provider is set up yet: add one on the admin interface's Providers page |
| `Provider 'x' is not used: Its stored keys cannot be decrypted` | `MAILGATE_SECRETS_KEY` changed: enter that provider's keys again on its edit page |
| `The setting Mailgate:... is ignored` | old provider settings are still in `.env` or the config file: remove them |
| `contains an invalid network` | a typo in `ALLOWED_NETWORKS`, `TRUSTED_PROXIES` or a site's `AllowedNetworks` |
| container restarts, log shows a SQL error | database not reachable, or the login cannot create tables |
| healthy but sites get 403 | the site's server is outside `ALLOWED_NETWORKS` (or behind the proxy without `TRUSTED_PROXIES`) |
| a site gets 401 with the right key | the key's hash is not in the `Sites` table (editing the config file after the first start has no effect), the site is disabled, or the key is bound to another address (the log says which) |
