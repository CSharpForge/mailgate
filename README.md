# mailgate

A small, self-hosted email gateway. Your sites send mail through one HTTP API; mailgate handles queueing, retries, templates, delivery events and suppression, and hands each message to an email provider.

> **Status: early development.** Provider rotation, the queue dispatcher and SQL Server persistence are implemented; the API, background worker and provider adapters are not yet. See [docs/design.md](docs/design.md) and [docs/specs](docs/specs/README.md).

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

## License

[MIT](LICENSE)
