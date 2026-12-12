# mailgate

A small, self-hosted email gateway. Your sites send mail through one HTTP API; mailgate handles queueing, retries, templates, delivery events and suppression, and hands each message to an email provider.

> **Status: early development.** Provider rotation, the queue, the background worker, SQL Server persistence, the send API, delivery tracking, the suppression list and the admin interface are implemented. The Brevo, Mailjet, Mailtrap, Resend, SMTP2GO, Mailgun, Elastic Email and MailerSend adapters are implemented (none has been tried against a live account yet), and the service refuses to start unless every provider in the rotation list has an adapter and credentials. See [docs/design.md](docs/design.md) and [docs/specs](docs/specs/README.md).

## Why

Running several sites means every site needs email. Wiring each one to a provider duplicates API keys, bounce handling and templates, and ties every site to that provider. mailgate puts one service in the middle so sites only know mailgate.

## Features

- `POST /v1/emails` with an API key per site
- Per-site allowed sender domains, rate limits and templates
- Persisted queue with background sending and retry with backoff
- Free-tier rotation: sends through one provider until its free quota is used up, then switches to the next (Brevo, Mailjet, Mailtrap, Resend, SMTP2GO, Mailgun, Elastic Email, MailerSend)
- Provider adapters behind one interface, so more can be added
- Provider webhooks to track delivered, bounced and spam events
- Suppression list so bounced or unsubscribed addresses are never mailed again
- A private admin interface: sites and keys, message log, provider usage, suppression list (off by default)

## Planned stack

.NET 10, ASP.NET Core, SQL Server with EF Core, run in Docker. Developed test-first against specs in `docs/specs`.

## Configuration

Settings live under `Mailgate` in `appsettings.json` and can be overridden with environment variables
(`Mailgate__Worker__IdleDelaySeconds=5`) or `dotnet user-secrets`. See [docs/specs/worker.md](docs/specs/worker.md) and
[docs/specs/sites.md](docs/specs/sites.md).

- `ConnectionStrings:Default`: SQL Server. The schema is created at startup.
- `Mailgate:Sender:Address`: the From address on your shared sending domain (authenticated at the provider).
- `Mailgate:Rotation:Providers`: providers in priority order, each with `Name`, `Limit` and `Window` (`Daily` or
  `Monthly`). Only providers listed here need credentials.

| `Name` | Credentials (secrets: use environment variables like `Mailgate__Brevo__ApiKey`, or `dotnet user-secrets`) | Documented free quota | Spec |
|---|---|---|---|
| `brevo` | `Mailgate:Brevo:ApiKey` | 300 per day ([Brevo](https://www.brevo.com/free-smtp-server/)) | [brevo.md](docs/specs/brevo.md) |
| `mailjet` | `Mailgate:Mailjet:ApiKey`, `Mailgate:Mailjet:SecretKey` | 200 per day, 6,000 per month ([Mailjet](https://www.mailjet.com/pricing/)) | [mailjet.md](docs/specs/mailjet.md) |
| `mailtrap` | `Mailgate:Mailtrap:ApiToken` | 150 per day, 4,000 per month ([Mailtrap](https://mailtrap.io/pricing/)) | [mailtrap.md](docs/specs/mailtrap.md) |
| `resend` | `Mailgate:Resend:ApiKey` | 100 per day, 3,000 per month ([Resend](https://resend.com/docs/knowledge-base/resend-sending-limits)) | [resend.md](docs/specs/resend.md) |
| `smtp2go` | `Mailgate:Smtp2go:ApiKey` | 1,000 per month ([SMTP2GO](https://www.smtp2go.com/pricing/)) | [smtp2go.md](docs/specs/smtp2go.md) |
| `mailgun` | `Mailgate:Mailgun:ApiKey`, `Mailgate:Mailgun:Domain`, `Mailgate:Mailgun:Region` (`US` or `EU`) | 100 per day, 3,000 per month ([Mailgun](https://www.mailgun.com/pricing/)) | [mailgun.md](docs/specs/mailgun.md) |
| `elasticemail` | `Mailgate:ElasticEmail:ApiKey` (SendHttp access) | 100 per day, 3,000 per month ([Elastic Email](https://elasticemail.com/email-api-pricing)) | [elasticemail.md](docs/specs/elasticemail.md) |
| `mailersend` | `Mailgate:MailerSend:ApiToken` | 500 per month, 100 API requests per day ([MailerSend](https://www.mailersend.com/pricing)); use `Limit` 16 `Daily` | [mailersend.md](docs/specs/mailersend.md) |

Every provider also needs `Mailgate:Sender:Address`: a From address on your shared sending domain, verified at each
provider you use. Quotas change; confirm them on each provider's own page before relying on them. Example (daily
limits first, in the order tried): `Mailgate__Rotation__Providers__0__Name=brevo`, `...__0__Limit=300`,
`...__0__Window=Daily`, then index 1 for the next provider.

Create a site key and its hash (give the site the key; only the hash is kept). On the first start the sites listed in `Mailgate:Sites` are stored in the database and that list is ignored afterwards;
later changes are made in the admin interface (Sites), or in the `Sites` table as a fallback (see [deploy/README.md](deploy/README.md), "Change a site"):

```bash
key=$(openssl rand -hex 32); echo "$key"; printf %s "$key" | sha256sum
```

## Running it (Docker)

One container plus your SQL Server. `./deploy/smoke-test.sh` builds the image and checks 24 things end to end with a throwaway database. The full
procedure (database, configuration, Nginx Proxy Manager, DNS, checks from outside) is in [deploy/README.md](deploy/README.md); the short version:

```bash
cp .env.example .env && cp deploy/mailgate.example.json config/mailgate.json   # fill both in
docker compose up -d --build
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
- **Keep secrets out of the repository**: provider keys, webhook secrets, site keys and the connection string go in environment variables or user-secrets.
- **Admin interface** (off by default; spec: [docs/specs/admin.md](docs/specs/admin.md)): a single owner account that signs in with a name and a password of at least 14 characters (no second factor), created on a first-run page guarded by a one-time code in the log, behind the same network check, with CSRF protection, a script-free page policy and an audit log. It has sign-in, the audit log, the Sites pages (create, edit, new key, disable), the message log (masked recipients, filters, exact-address search), the providers page (free-quota use) and the suppression list (search, add, remove); old messages are cleaned up automatically: the subject and bodies are erased 7 days after a message finishes and the message is deleted after 90 days (`Mailgate:Retention`). See [deploy/README.md](deploy/README.md), "Turn on the admin interface".

## Connecting a .NET site

Two small libraries live in this repository: `Mailgate.Client` (a typed client with safe retries) and `Mailgate.Client.Identity`
(makes ASP.NET Core Identity send its emails through mailgate). Both target .NET 10.

1. Give your site the library. Build the packages once and add the folder as a package source (nothing is published publicly):

   ```bash
   dotnet pack src/Mailgate.Client -c Release -o ~/mailgate-packages -p:Version=0.1.0
   dotnet pack src/Mailgate.Client.Identity -c Release -o ~/mailgate-packages -p:Version=0.1.0
   dotnet nuget add source ~/mailgate-packages --name mailgate
   dotnet add package Mailgate.Client.Identity   # also brings Mailgate.Client; use Mailgate.Client alone if the site has no Identity
   ```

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

Each provider you use needs a webhook pointing at your mailgate host, plus a matching secret in mailgate's settings. Without a
secret that provider has no webhook endpoint (and startup warns that its bounces are not tracked).

| Provider | Webhook URL | Secret setting | How the provider proves the call |
|---|---|---|---|
| Brevo | `https://<host>/webhooks/brevo` | `Mailgate:Webhooks:Brevo:Secret` | Not signed. Add the header `X-Webhook-Token: <secret>` to the webhook (Brevo's API `headers` field). |
| Mailjet | `https://<host>/webhooks/mailjet` | `Mailgate:Webhooks:Mailjet:Secret` | Not signed. Use Basic authentication in the callback URL (`https://mailgate:<secret>@<host>/webhooks/mailjet`). |
| Mailtrap | `https://<host>/webhooks/mailtrap` | `Mailgate:Webhooks:Mailtrap:SigningSecret` | HMAC signature; paste the webhook's signing secret. |
| Resend | `https://<host>/webhooks/resend` | `Mailgate:Webhooks:Resend:SigningSecret` | Svix signature; paste the `whsec_...` secret. |
| SMTP2GO | `https://<host>/webhooks/smtp2go` | `Mailgate:Webhooks:Smtp2go:Secret` | Not signed. Put `Bearer <secret>` in the webhook's Authorization header field and choose the JSON output type. |
| Mailgun | `https://<host>/webhooks/mailgun` | `Mailgate:Webhooks:Mailgun:SigningKey` | HMAC signature; paste the HTTP webhook signing key (Settings, API Security), not the API key. |
| MailerSend | `https://<host>/webhooks/mailersend` | `Mailgate:Webhooks:MailerSend:SigningSecret` | HMAC signature; paste the webhook's signing secret (webhook version 2). |
| Elastic Email | none | none | Webhooks are not included on Elastic Email's free plan, so its bounces are not tracked (startup warns). |

Set secrets as environment variables (for example `Mailgate__Webhooks__Resend__SigningSecret`) or with `dotnet user-secrets`.
Generate a shared secret for Brevo, Mailjet or SMTP2GO with `openssl rand -hex 32`. Details and limits: [docs/specs/webhooks.md](docs/specs/webhooks.md),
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

curl https://mail.example.test/v1/emails/<id> -H "X-Api-Key: $KEY"
# 200 {"id":"...","status":"Sent","attempts":0,"provider":"brevo","delivery":"Delivered",...}
```

See [docs/specs/send-api.md](docs/specs/send-api.md).

## License

[MIT](LICENSE)
