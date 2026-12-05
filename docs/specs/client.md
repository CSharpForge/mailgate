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

## Verification

Unit tests use a scripted HTTP handler. `ClientEndToEndTests` run the client against the real mailgate API in memory, including a
lost answer that forces a retry.

## Known limitations

- Distribution is by project reference or a package built with `dotnet pack`; nothing is published to a public package feed.
- No local queue: if mailgate is down for longer than the retries, the call throws and the site decides what to do.

## Change log

- 2026-12-04: Initial spec and implementation (CLN-001 to CLN-014).
