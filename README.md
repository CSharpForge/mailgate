# mailgate

A small, self-hosted email gateway. Your sites send mail through one HTTP API; mailgate handles queueing, retries, templates, delivery events and suppression, and hands each message to an email provider.

> **Status: early development.** Provider rotation, the queue, the background worker, SQL Server persistence and the send API are implemented. The Brevo adapter is implemented; Mailjet, Mailtrap and Resend adapters are not yet, and the service refuses to start unless every provider in the rotation list has an adapter. See [docs/design.md](docs/design.md) and [docs/specs](docs/specs/README.md).

## Why

Running several sites means every site needs email. Wiring each one to a provider duplicates API keys, bounce handling and templates, and ties every site to that provider. mailgate puts one service in the middle so sites only know mailgate.

## Planned features

- `POST /v1/emails` with an API key per site
- Per-site allowed sender domains, rate limits and templates
- Persisted queue with background sending and retry with backoff
- Free-tier rotation: sends through one provider until its free quota is used up, then switches to the next (Brevo, Mailjet, Mailtrap, Resend first)
- Provider adapters behind one interface, so more can be added
- Provider webhooks to track delivered, bounced and spam events
- Suppression list so bounced or unsubscribed addresses are never mailed again
- Minimal log view per site

## Planned stack

.NET 10, ASP.NET Core, SQL Server with EF Core, run in Docker. Developed test-first against specs in `docs/specs`.

## Configuration

Settings live under `Mailgate` in `appsettings.json` and can be overridden with environment variables
(`Mailgate__Worker__IdleDelaySeconds=5`) or `dotnet user-secrets`. See [docs/specs/worker.md](docs/specs/worker.md) and
[docs/specs/sites.md](docs/specs/sites.md).

- `ConnectionStrings:Default`: SQL Server. The schema is created at startup.
- `Mailgate:Sender:Address`: the From address on your shared sending domain (authenticated at the provider).
- `Mailgate:Brevo:ApiKey`: your Brevo API key. Secret: use the environment variable `Mailgate__Brevo__ApiKey` or
  `dotnet user-secrets`, never a file in the repo. See [docs/specs/brevo.md](docs/specs/brevo.md).
- `Mailgate:Rotation:Providers`: providers in priority order, each with `Name` (`brevo`), `Limit` and `Window` (`Daily` or
  `Monthly`). Take the quotas from each provider's own pricing page.
- `Mailgate:Sites`: one entry per site with `Id`, `DisplayName`, optional `ReplyTo`, `RatePerMinute` and `ApiKeySha256`.

Create a site key and its hash (give the site the key, put only the hash in configuration):

```bash
key=$(openssl rand -hex 32); echo "$key"; printf %s "$key" | sha256sum
```

## API

```bash
curl -X POST https://mail.example.test/v1/emails \
  -H "X-Api-Key: $KEY" -H "Content-Type: application/json" \
  -d '{"to":"user@example.test","subject":"Hello","textBody":"Hi"}'
# 202 {"id":"...","status":"Queued"}

curl https://mail.example.test/v1/emails/<id> -H "X-Api-Key: $KEY"
# 200 {"id":"...","status":"Sent","attempts":0,"provider":"brevo",...}
```

See [docs/specs/send-api.md](docs/specs/send-api.md).

## License

[MIT](LICENSE)
