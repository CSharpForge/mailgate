# mailgate

A small, self-hosted email gateway. Your sites send mail through one HTTP API; mailgate handles queueing, retries, templates, delivery events and suppression, and hands each message to an email provider.

> **Status: early development.** Provider rotation, the queue, the background worker, SQL Server persistence, the send API, delivery tracking, the suppression list and the admin interface are implemented. The Brevo, Mailjet, Resend, AhaSend, Maileroo, SendPulse, Emailit and ZeptoMail adapters are implemented (none has been tried against a live account yet), and providers are set up in the admin interface after the first start (mailgate accepts mail and holds it in the queue until one exists). See [docs/design.md](docs/design.md) and [docs/specs](docs/specs/README.md).

## Why

Running several sites means every site needs email. Wiring each one to a provider duplicates API keys, bounce handling and templates, and ties every site to that provider. mailgate puts one service in the middle so sites only know mailgate.

## Features

- `POST /v1/emails` with an API key per site: several To, CC and BCC addresses (50 in all) and attachments (32 files, 10 MB), with delivery tracked per recipient
- Per-site keys, From names, From addresses (each site can send from its own domain), Reply-To addresses and rate limits
- Persisted queue with background sending and retry with backoff
- Free-tier rotation: sends through one provider until its free quota is used up, then switches to the next (Brevo, Mailjet, Resend, AhaSend, Maileroo, SendPulse, Emailit, ZeptoMail); a provider can be limited to the domains verified there
- Provider adapters behind one interface, so more can be added
- Provider webhooks to track delivered, bounced and spam events
- Suppression list so bounced or unsubscribed addresses are never mailed again
- Templates per site, edited in the admin interface and filled in with `{{name}}` values when a site sends ([docs/specs/templates.md](docs/specs/templates.md))
- A private admin interface (on by default): providers (keys stored encrypted, a test send through any one of them), sites and keys, templates, message log, provider usage, suppression list
- Sending domains set up from the admin interface: a domain is added at every provider whose API allows it (Brevo, Mailjet, Resend, AhaSend, Maileroo, Emailit), their DNS records are added to Cloudflare after you confirm, and verification is checked; a daily health check reads public DNS (SPF lookup count, DMARC, each provider's records, lost verification) and alerts on new problems ([docs/specs/domains.md](docs/specs/domains.md))

## Planned stack

.NET 10, ASP.NET Core, SQL Server with EF Core, run in Docker. Developed test-first against specs in `docs/specs`.

## Configuration

Only a few settings are configuration (under `Mailgate` in `appsettings.json`, overridable with environment variables such as
`Mailgate__Worker__IdleDelaySeconds=5`, or `dotnet user-secrets`). See [docs/specs/worker.md](docs/specs/worker.md) and [docs/specs/sites.md](docs/specs/sites.md).

- `ConnectionStrings:Default`: SQL Server. The schema is created at startup.
- `Mailgate:Secrets:Key` (required): 64 hex characters (`openssl rand -hex 32`). It encrypts the provider keys stored in the database; keep a copy.

**Providers are not configuration.** After the first start, open the admin interface's **Providers** page and add providers in the order to use them
(each site sends from its own From address, set on the **Sites** page; there is no shared one). Each needs its API key; the free quota is pre-filled and can be left empty for no limit; a webhook
secret is optional. Keys are stored encrypted (AES-256-GCM) and never shown again. Changes apply to the next email, with no restart. Until a
provider exists, mailgate accepts mail and keeps it queued. Spec: [docs/specs/provider-setup.md](docs/specs/provider-setup.md).

Only providers whose free plan can send for more than one domain are offered, so every provider can serve every site (PRV-019).
Mailtrap, Mailgun and MailerSend were removed on 2026-12-13 because their free plans allow one sending domain.

| Provider | What the page asks for | Documented free quota | Sending domains on the free plan | Spec |
|---|---|---|---|---|
| Brevo | API key | 300 per day ([Brevo](https://www.brevo.com/free-smtp-server/)) | no limit in the free plan's listed limits | [brevo.md](docs/specs/brevo.md) |
| Mailjet | API key, secret key | 200 per day, 6,000 per month ([Mailjet](https://www.mailjet.com/pricing/)) | up to 100 senders (addresses or domains) per API key | [mailjet.md](docs/specs/mailjet.md) |
| Resend | API key | 100 per day, 3,000 per month ([Resend](https://resend.com/docs/knowledge-base/resend-sending-limits)) | 3 | [resend.md](docs/specs/resend.md) |
| AhaSend | account ID, API key | 1,000 per month ([AhaSend](https://ahasend.com/pricing)) | 3 | [ahasend.md](docs/specs/ahasend.md) |
| Maileroo | sending key | 3,000 per month ([Maileroo](https://maileroo.com/pricing)) | 2 | [maileroo.md](docs/specs/maileroo.md) |
| SendPulse | API key | 12,000 per month, 50 per hour ([SendPulse](https://sendpulse.com/pricing/smtp)) | 2 | [sendpulse.md](docs/specs/sendpulse.md) |
| Emailit | API key | 100 per day, 3,000 per month ([Emailit](https://emailit.com/pricing/)) | 3 | [emailit.md](docs/specs/emailit.md) |
| ZeptoMail | data center, Send Mail token | one-time free credit: 10,000 emails for 6 months, 100 per day until Zoho reviews the account ([ZeptoMail](https://www.zoho.com/zeptomail/pricing.html)) | 100 | [zeptomail.md](docs/specs/zeptomail.md) |

Quotas change; confirm them on each provider's own page before relying on them.

Create a site key and its hash (give the site the key; only the hash is kept). Sites are normally created in the admin interface (Sites). As a one-time seed, the sites listed in `Mailgate:Sites` are stored in the database on the first start and that list is ignored afterwards
(see [deploy/README.md](deploy/README.md), "Change a site"):

```bash
key=$(openssl rand -hex 32); echo "$key"; printf %s "$key" | sha256sum
```

## Running it (Docker)

One container plus your SQL Server. `./deploy/smoke-test.sh` builds the image and checks 25 things end to end with a throwaway database. The full
procedure (database, configuration, Nginx Proxy Manager, DNS, checks from outside) is in [deploy/README.md](deploy/README.md); the short version:

```bash
cp .env.example .env            # fill in the database and MAILGATE_SECRETS_KEY (openssl rand -hex 32)
docker compose up -d --build
docker compose logs mailgate | grep "setup code"   # then open /admin/setup, and add providers on /admin/providers
```

Spec: [docs/specs/operations.md](docs/specs/operations.md).

## Security: one owner

Mailgate is built for one owner and their own sites, so it is closed by default. Details and tests: [docs/specs/access.md](docs/specs/access.md).

- **Only your networks can use the API.** Anything outside `Mailgate:Access:AllowedNetworks` gets an empty `403`, before any key is looked at. The default is
  this machine and private networks (`127.0.0.0/8`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, IPv6 local ranges). A site on another network
  (a VPS, say) needs its address added, for example `Mailgate__Access__AllowedNetworks__0=203.0.113.0/24`. Listing `0.0.0.0/0` opens it to the world
  (it logs a warning); do not.
- **Behind Nginx Proxy Manager, tell mailgate who the proxy is.** Every request then arrives from the proxy's private address, which would look
  "local". Set `Mailgate__Access__TrustedProxies__0=<the proxy's address or range>` (for a Docker network, its subnet such as `172.18.0.0/16`) so mailgate uses
  the real caller's address from `X-Forwarded-For`. A request carrying forwarding headers from anyone else, or a forwarding chain longer than the proxy's own
  entry, is refused instead of guessed at.
- **Only `/webhooks/*` should face the internet**, because the email providers call it. Each call must carry its provider's secret or signature. In the proxy,
  publish only that path to the public; keep `/v1/*` reachable from your own networks.
- **API keys** are random 256-bit values, one per site, stored only as hashes, and rate limited per site. Generate with `openssl rand -hex 32`.
- **Bind each key to its site's address** (`AllowedNetworks` on the site): a leaked key is then useless from anywhere else, and the wrong-place
  attempt looks exactly like an unknown key, plus a log line naming the site and the address.
- **The OpenAPI description is off** unless `Mailgate:OpenApi:Enabled` is true. Responses carry no-store and anti-sniffing headers, and no `Server` header.
- **Keep secrets out of the repository**: the connection string and the secrets key go in environment variables or user-secrets; provider keys and webhook secrets are entered in the admin interface and stored encrypted with that key.
- **Admin interface** (on by default; spec: [docs/specs/admin.md](docs/specs/admin.md)). Without a TLS proxy it is served over plain HTTP to private networks only (`Mailgate:Admin:AllowPlainHttpOnPrivateNetworks`, on by default): the password then crosses your LAN unencrypted, so switch it off once a TLS proxy is in front. It is a single owner account that signs in with a name and a password of at least 14 characters (no second factor), created on a first-run page guarded by a one-time code in the log, behind the same network check, with CSRF protection, a script-free page policy and an audit log. It has sign-in, the audit log, the Sites pages (create, edit, new key, disable), the Templates pages (create, edit, preview, remove), the message log (masked recipients, filters, exact-address search, sending failed messages again), the providers page (add, edit, reorder and remove providers, free-quota use, and a test send through one provider), the domains page (set up sending domains at the providers and in Cloudflare, and a daily health check of their DNS, `Mailgate:DomainHealth`) and the suppression list (search, add, remove); old messages are cleaned up automatically: the subject and bodies are erased 7 days after a message finishes and the message is deleted after 90 days (`Mailgate:Retention`). See [deploy/README.md](deploy/README.md), "First start: the admin interface".

## Connecting a .NET site

Two small libraries live in this repository: `Mailgate.Client` (a typed client with safe retries) and `Mailgate.Client.Identity`
(makes ASP.NET Core Identity send its emails through mailgate). Both target .NET 10.

1. Give your site the library. The packages are published to GitHub Packages by pushing a tag `client-v<version>` (workflow
   `.github/workflows/publish-client.yml`, spec [docs/specs/client.md](docs/specs/client.md)). GitHub asks for a personal access token
   (classic) with only the `read:packages` scope to install them. Add a `nuget.config` next to the site's solution that reads the token
   from an environment variable and maps only `Mailgate.*` to that feed:

   ```xml
   <configuration>
     <packageSources>
       <clear />
       <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
       <add key="mailgate" value="https://nuget.pkg.github.com/CSharpForge/index.json" />
     </packageSources>
     <packageSourceCredentials>
       <mailgate>
         <add key="Username" value="YOUR_GITHUB_USER_NAME" />
         <add key="ClearTextPassword" value="%MAILGATE_PACKAGES_TOKEN%" />
       </mailgate>
     </packageSourceCredentials>
     <packageSourceMapping>
       <packageSource key="nuget.org"><package pattern="*" /></packageSource>
       <packageSource key="mailgate"><package pattern="Mailgate.*" /></packageSource>
     </packageSourceMapping>
   </configuration>
   ```

   Then `dotnet add package Mailgate.Client.Identity` (it also brings `Mailgate.Client`; use `Mailgate.Client` alone if the site has
   no Identity). In a Dockerfile, pass the token as a build secret
   (`RUN --mount=type=secret,id=mailgate_packages_token,env=MAILGATE_PACKAGES_TOKEN dotnet restore ...`), never as a build argument.

2. In `Program.cs`:

   ```csharp
   builder.Services.AddMailgateClient(builder.Configuration);  // reads Mailgate:BaseAddress and Mailgate:ApiKey
   builder.Services.AddMailgateEmailSender();                  // only for Identity sites; call it after AddIdentity/AddDefaultIdentity
   ```

3. Settings: `Mailgate__BaseAddress=https://mail.example.com/` and `Mailgate__ApiKey=<the site's key>` (environment variables or
   `dotnet user-secrets`; the key is a secret). Missing or wrong settings stop the site at start-up with a message naming them.

Sending from your own code:

```csharp
public class ContactController(IMailgateClient mail) : Controller
{
    public async Task<IActionResult> Send(ContactForm form)
    {
        var result = await mail.SendAsync(new MailgateMessage("owner@example.com", "Contact form", TextBody: form.Message, ReplyTo: form.Email));
        return result switch
        {
            MailgateSendResult.Accepted => Ok(),
            MailgateSendResult.Suppressed => Ok(),            // that address bounced or opted out
            MailgateSendResult.Invalid invalid => BadRequest(invalid.Errors),
            _ => StatusCode(500),
        };
    }
}
```

- `Accepted` means mailgate queued it; `GetStatusAsync(id)` tells you later whether it was sent and delivered.
- Temporary failures (mailgate restarting, a lost answer) are retried automatically and safely: every attempt carries the same
  idempotency key, so a message is never sent twice. Misconfiguration or a long outage throws `MailgateException`.
- A site already using Identity's `IEmailSender` (like Fortlens) only needs the two lines above; its account emails then go through
  mailgate, with the same suppression, rotation and delivery tracking as everything else.

Details: [docs/specs/client.md](docs/specs/client.md), [docs/specs/client-identity.md](docs/specs/client-identity.md).

## Connecting a site in another language

Any language can use the HTTP API directly (see [API](#api) below). Two ready-made, dependency-free examples that behave like the .NET
client (safe retries with one idempotency key, results for invalid and suppressed, errors for a rejected key) are in
[docs/examples](docs/examples):

- Node 18+: [`docs/examples/node/mailgate.mjs`](docs/examples/node/mailgate.mjs) and a runnable [`example.mjs`](docs/examples/node/example.mjs).
- Python 3.9+: [`docs/examples/python/mailgate.py`](docs/examples/python/mailgate.py) and a runnable [`example.py`](docs/examples/python/example.py).

```bash
MAILGATE_URL=https://mail.example.com/ MAILGATE_KEY=<the site's key> node docs/examples/node/example.mjs someone@example.com
MAILGATE_URL=https://mail.example.com/ MAILGATE_KEY=<the site's key> python3 docs/examples/python/example.py someone@example.com
```

Both were run against the real service (real database, real HTTP): send, status, idempotent replay, field errors and a wrong key.
For other languages, the OpenAPI description is committed at [`docs/openapi/mailgate.v1.json`](docs/openapi/mailgate.v1.json) (and served at
`/openapi/v1.json` when `Mailgate:OpenApi:Enabled` is true), so tools such as OpenAPI Generator can build a typed client from it. I have not tried any particular generator.

## Webhooks and suppression

Providers tell mailgate what happened to each message (delivered, bounced, spam complaint, unsubscribed). Mailgate records the
state on the message (visible as `delivery` in the status endpoint) and adds addresses that hard-bounced, were invalid,
complained or unsubscribed to a suppression list shared by all sites. Mailgate never sends to a suppressed address, and a
request for one gets `422`.

Each provider you use needs a webhook pointing at your mailgate host, plus a matching webhook secret entered on that provider's edit page in the
admin interface. Without a secret that provider has no webhook endpoint (and startup warns that its bounces are not tracked). The webhook path must be
reachable from the internet, so a mailgate that is only on your LAN cannot receive them.

| Provider | Webhook URL | Webhook secret on the Providers page | How the provider proves the call |
|---|---|---|---|
| Brevo | `https://<host>/webhooks/brevo` | one you make up | Not signed. Add the header `X-Webhook-Token: <secret>` to the webhook (Brevo's API `headers` field). |
| Mailjet | `https://<host>/webhooks/mailjet` | one you make up | Not signed. Use Basic authentication in the callback URL (`https://mailgate:<secret>@<host>/webhooks/mailjet`). |
| Resend | `https://<host>/webhooks/resend` | Resend's `whsec_...` secret | Svix signature; paste the `whsec_...` secret. |
| AhaSend | `https://<host>/webhooks/ahasend` | AhaSend's `aha-whsec-...` secret | Standard Webhooks signature; paste the webhook's secret. |
| Maileroo | `https://<host>/webhooks/maileroo` | Maileroo's shared secret | HMAC signature of the body; paste the webhook's secret. |
| Emailit | `https://<host>/webhooks/emailit` | Emailit's `whsec_...` secret | HMAC signature of the timestamp and body; paste the webhook's secret. |
| ZeptoMail | `https://<host>/webhooks/zeptomail` | one you make up | Add an authorization header named `X-Webhook-Token` with the secret on the ZeptoMail webhook. |

Generate a shared secret for Brevo, Mailjet or ZeptoMail with `openssl rand -hex 32`. Details and limits: [docs/specs/webhooks.md](docs/specs/webhooks.md),
[docs/specs/suppression.md](docs/specs/suppression.md), [docs/specs/delivery.md](docs/specs/delivery.md).

To let a suppressed address be mailed again (a false positive), delete its row: `DELETE FROM Suppressions WHERE Address = 'user@example.com'`.

## API

```bash
curl -X POST https://mail.example.test/v1/emails \
  -H "X-Api-Key: $KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: order-1234-welcome" \
  -d '{"to":"user@example.test","subject":"Hello","textBody":"Hi"}'
# 202 {"id":"...","status":"Queued"}
# Repeating the same Idempotency-Key returns the same id (header Idempotent-Replayed: true) and sends nothing twice.

# With a template made on the admin Templates page: send its name and the values for its {{name}} placeholders.
curl -X POST https://mail.example.test/v1/emails \
  -H "X-Api-Key: $KEY" -H "Content-Type: application/json" \
  -d '{"to":"user@example.test","template":"welcome","values":{"name":"Ada","link":"https://example.test/start"}}'

# Several recipients and a file: to is one address or an array, cc and bcc are arrays, content is base64.
curl -X POST https://mail.example.test/v1/emails \
  -H "X-Api-Key: $KEY" -H "Content-Type: application/json" \
  -d '{"to":["a@example.test","b@example.test"],"cc":["c@example.test"],"subject":"Report","textBody":"Attached.",
       "attachments":[{"filename":"report.pdf","contentType":"application/pdf","content":"JVBERi0xLjQK..."}]}'
# Each recipient counts as one send against the providers' free quotas. A suppressed address is left out (the status marks it);
# 422 only when no To address is left.

curl https://mail.example.test/v1/emails/<id> -H "X-Api-Key: $KEY"
# 200 {"id":"...","status":"Sent","attempts":0,"provider":"brevo","delivery":"Delivered",
#      "recipients":[{"kind":"To","suppressed":false,"delivery":"Delivered",...},...]}   (never the addresses)
```

See [docs/specs/send-api.md](docs/specs/send-api.md).

## License

[MIT](LICENSE)
