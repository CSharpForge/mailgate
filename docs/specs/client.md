# Spec: .NET client

Status: Implemented
ID prefix: CLN
Owner area: src/Mailgate.Client

## Purpose

Sites should not hand-write HTTP calls to mailgate. `Mailgate.Client` is a small library: a site adds one line to its start-up code
and two settings (mailgate's address and the site's API key) and gets a typed client that sends, retries safely and reports what
happened.

## Requirements

- **CLN-001** `SendAsync` MUST POST to `v1/emails` under the configured address with the API key in `X-Api-Key`, a JSON body with `to`, `subject`, `htmlBody`, `textBody` and `replyTo` (each only when set) and an `Idempotency-Key` header: the caller's key when given, otherwise a new random one. — tests: MailgateClientTests
- **CLN-002** HTTP 202 MUST give an Accepted result with the message id, flagged as replayed when the answer carries `Idempotent-Replayed: true`. — tests: MailgateClientTests
- **CLN-003** HTTP 400 MUST give an Invalid result listing the problem fields and their messages. — tests: MailgateClientTests
- **CLN-004** HTTP 422 MUST give a Suppressed result with the reason. — tests: MailgateClientTests
- **CLN-005** HTTP 401 and 403 MUST throw a `MailgateException` of kind Unauthorized naming the API key and address settings, without retrying. — tests: MailgateClientTests
- **CLN-006** HTTP 429, 500, 502, 503 and 504, network errors and timeouts MUST be retried up to `MaxRetries` times with a doubling delay, every attempt carrying the same idempotency key. — tests: MailgateClientTests, ClientEndToEndTests
- **CLN-007** When the attempts run out the client MUST throw a `MailgateException` of kind RateLimited (last answer 429) or Unavailable (anything else). — tests: MailgateClientTests
- **CLN-008** Any other status MUST throw a `MailgateException` of kind Unexpected naming the status, without retrying. — tests: MailgateClientTests
- **CLN-009** A cancellation requested by the caller MUST stop the call at once, without retrying. — tests: MailgateClientTests
- **CLN-010** `GetStatusAsync` MUST GET `v1/emails/{id}` with the key and return the status, return null on 404, and follow the error rules of CLN-005 to CLN-009. — tests: MailgateClientTests, ClientEndToEndTests
- **CLN-011** Exception messages MUST NOT contain the API key, a recipient, a subject or a body. — tests: MailgateClientTests
- **CLN-012** The address MUST be absolute and https (http is allowed only for localhost); the API key MUST be set; retries MUST be 0 to 10; the timeout MUST be positive. Anything else MUST fail with a message naming the setting. — tests: MailgateClientOptionsTests
- **CLN-013** `AddMailgateClient` MUST register `IMailgateClient`, bind the `Mailgate` configuration section (or a given one), validate the settings when the application starts, and keep a path in the address (for example `https://host/mail/`). — tests: ClientRegistrationTests, MailgateClientTests
- **CLN-014** Against a real mailgate API the client MUST send, report status, and surface invalid, suppressed and wrongly keyed requests as specified above. — tests: ClientEndToEndTests
- **CLN-015** Pushing a tag `client-v<major>.<minor>.<patch>` MUST run the client tests, then pack `Mailgate.Client` and `Mailgate.Client.Identity` at that version and publish both to the repository owner's GitHub Packages NuGet feed (`.github/workflows/publish-client.yml`). No other push or event MUST publish, and a tag that is not a version MUST fail without publishing. — tests: PackagePublishingTests
- **CLN-016** The publishing workflow MUST use only the workflow's own `GITHUB_TOKEN`, with read access to the code and write access to packages; no stored token publishes. — tests: PackagePublishingTests
- **CLN-017** `MailgateMessage.FromTemplate` MUST make a message that sends `template` and `values` (templates.md TPL-004) and no `subject`, `htmlBody` or `textBody`; the rest of `SendAsync` (key, retries, results) is unchanged. — tests: MailgateClientTests
- **CLN-018** `MailgateMessage` MUST let a site add more To addresses (`MoreTo`), `Cc`, `Bcc` and `Attachments` (file name, bytes and an optional content type, sent as base64) as send-api.md API-017 and API-018 describe; a message with one To address MUST still send `to` as a string. `GetStatusAsync` MUST return each recipient's kind, suppression and delivery (API-021). — tests: MailgateClientTests

## Behaviour and edge cases

- Settings (in the site's configuration): `Mailgate:BaseAddress` (for example `https://mail.example.com/`) and `Mailgate:ApiKey` (secret:
  environment variable `Mailgate__ApiKey` or `dotnet user-secrets`). Optional: `Mailgate:Timeout` (default 30 seconds),
  `Mailgate:MaxRetries` (default 2), `Mailgate:RetryDelay` (default 300 ms, doubling).
- Retrying is safe because every attempt has the same idempotency key: if mailgate accepted a message but the answer was lost, the retry
  returns the original message instead of sending a second email.
- 202 means mailgate queued the message, not that it was delivered. Use `GetStatusAsync` to follow it.
- Invalid and Suppressed are normal outcomes, returned as results. Misconfiguration and outages are exceptions.

## Security and privacy notes

The API key is sent only in the `X-Api-Key` header and never put in logs or exception messages. Plain http is refused except for
localhost so keys are not sent in clear text.

## Configuration

See above. The package targets .NET 10 and uses the ASP.NET Core shared framework.

## Installing the packages

Sites restore the packages from `https://nuget.pkg.github.com/CSharpForge/index.json`. GitHub Packages accepts only a personal access
token (classic) for NuGet installs, so each site needs one with the `read:packages` scope only. It is a secret: it goes in an environment
variable read by the site's `nuget.config` (`%VAR%` syntax, also on Linux) or, in Docker builds, a build secret, never in a repository
or an image layer. Use package source mapping so only `Mailgate.*` is looked up on that feed.

## Verification

Unit tests use a scripted HTTP handler. `PackagePublishingTests` read the publishing workflow. `ClientEndToEndTests` run the client against the real mailgate API in memory, including a
lost answer that forces a retry.

## Known limitations

- Packages are published only to GitHub Packages (CLN-015), not to nuget.org; installing needs a classic token with `read:packages`.
- No local queue: if mailgate is down for longer than the retries, the call throws and the site decides what to do.

## Change log

- 2026-12-19: New CLN-018: more To addresses, CC, BCC and files, and each recipient's status.
- 2026-12-18: New CLN-017: messages that use a site's template (templates.md).
- 2026-12-04: Initial spec and implementation (CLN-001 to CLN-014).
- 2026-12-13: CLN-015 and CLN-016 added at the owner's request: the packages are published to GitHub Packages by a GitHub Actions workflow, so sites built in Docker on other machines can restore them.
