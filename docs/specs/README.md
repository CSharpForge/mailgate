# mailgate specs

One spec per feature. A spec is the contract for that feature: what it must do, how that is verified, and
what it deliberately does not do. **Specs are maintained with every change to their feature**: if behaviour
changes, the spec changes in the same commit, and so do the tests.

## The rules

1. **No feature without a spec.** New endpoint, setting, provider adapter or user-visible behaviour means a new
   requirement (or a new spec from [SPEC-TEMPLATE.md](SPEC-TEMPLATE.md)) before or with the code.
2. **Test first.** Write or change the requirement, write the failing test, then the code.
3. **Every requirement names its tests** (`— tests: ClassA, ClassB`, or `manual`). IDs are stable; never reuse one.
4. **Update the change log** of every spec you touch, with the date and the requirement IDs affected.
5. **Commit specs with the code and tests** they describe.

`tests/Mailgate.Core.Tests/Specs/SpecConsistencyTests` enforces the mechanical part: required sections, unique
IDs, every cited test class exists, and the index below lists every spec. If one of those tests fails, the spec
or the code is out of date.

## Index

| Spec | Prefix | Covers |
|---|---|---|
| [provider-rotation.md](provider-rotation.md) | ROT | Choosing which provider sends, free-quota windows, failover |
| [queue.md](queue.md) | QUE | Message queue, dispatcher, retries, waiting for quota |
| [delivery.md](delivery.md) | DLV | Provider message ids and delivery state per message |
| [suppression.md](suppression.md) | SUP | Addresses that must never be mailed (bounces, spam complaints, unsubscribes) |
| [webhooks.md](webhooks.md) | HOK | Provider delivery reports: verification, parsing, effects |
| [operations.md](operations.md) | OPS | Container, compose, configuration file, health check |
| [access.md](access.md) | ACS | Single-owner lock-down: allowed networks, trusted proxy, security headers |
| [openapi.md](openapi.md) | OAS | Machine-readable API description for clients in any language |
| [client.md](client.md) | CLN | .NET client: sending, safe retries, setup |
| [client-identity.md](client-identity.md) | IDN | ASP.NET Core Identity email sender on top of the client |
| [worker.md](worker.md) | WRK | Background loop that sends queued messages, startup checks |
| [sites.md](sites.md) | SIT | Sites, API keys, per-site rate limits |
| [send-api.md](send-api.md) | API | `POST /v1/emails`, `GET /v1/emails/{id}`, validation |
| [brevo.md](brevo.md) | BRV | Brevo provider adapter and its error mapping |
| [elasticemail.md](elasticemail.md) | ELE | Removed 2026-12-13 (owner's choice: the free account needs a card to send; no webhooks); kept for its IDs |
| [mailgun.md](mailgun.md) | MGN | Removed 2026-12-13 (free plan allows one sending domain); kept for its IDs |
| [mailersend.md](mailersend.md) | MSD | Removed 2026-12-13 (free plan allows one sending domain); kept for its IDs |
| [mailjet.md](mailjet.md) | MLJ | Mailjet provider adapter and its error mapping |
| [ahasend.md](ahasend.md) | AHS | AhaSend provider adapter and its error mapping |
| [maileroo.md](maileroo.md) | MLR | Maileroo provider adapter and its error mapping |
| [sendpulse.md](sendpulse.md) | SPL | SendPulse provider adapter and its error mapping |
| [emailit.md](emailit.md) | EIT | Emailit provider adapter and its error mapping |
| [zeptomail.md](zeptomail.md) | ZPM | ZeptoMail (Zoho CPaaS) provider adapter and its error mapping |
| [postmark.md](postmark.md) | PMK | Removed 2026-12-13 (owner's choice); kept for its IDs |
| [sweego.md](sweego.md) | SWG | Removed 2026-12-13 (owner's choice); kept for its IDs |
| [mailtrap.md](mailtrap.md) | MTR | Removed 2026-12-13 (free plan allows one sending domain); kept for its IDs |
| [resend.md](resend.md) | RSD | Resend provider adapter and its error mapping |
| [smtp.md](smtp.md) | SMT | Removed 2026-12-13 (owner's choice); kept for its IDs |
| [smtp2go.md](smtp2go.md) | SGO | Removed 2026-12-13 (owner's choice); kept for its IDs |
| [alerts.md](alerts.md) | ALR | Failure alerts posted to a Discord channel |
| [domains.md](domains.md) | DOM | Sending domains set up at the providers through their APIs and in Cloudflare, from the admin Domains page |
| [provider-setup.md](provider-setup.md) | PRV | The From address and the providers (order, quotas, keys, webhook secrets) stored encrypted in the database and set up in the admin interface |
| [templates.md](templates.md) | TPL | Templates kept per site and filled in with `{{name}}` values when a site sends |
| [admin.md](admin.md) | ADM | **Implemented.** Private admin interface: sites and keys, message log, provider usage, suppression list, audit log and the clean-up of old messages (server-rendered Razor Pages) |

