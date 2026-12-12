# Spec: Background worker

Status: Implemented
ID prefix: WRK
Owner area: src/Mailgate.Core/Queue (DispatchLoop); src/Mailgate.Api (hosted service, startup checks)

## Purpose

Queued messages must be sent without anyone calling an endpoint. The worker is a loop that runs inside the API
process: it repeatedly asks the dispatcher (see queue.md) to process the next due message, waits when there is
nothing to do, and survives unexpected errors.

## Requirements

- **WRK-001** While messages are being processed the loop MUST NOT wait between them. — tests: DispatchLoopTests
- **WRK-002** When no message is due the loop MUST wait the idle delay before asking again. — tests: DispatchLoopTests
- **WRK-003** An unexpected error MUST be reported, the loop MUST wait the error delay, and it MUST then continue. — tests: DispatchLoopTests
- **WRK-004** Cancelling the loop MUST stop it promptly and MUST NOT be reported as an error. — tests: DispatchLoopTests
- **WRK-005** The worker MUST start with the application and send queued messages without any request. — tests: ApiEndToEndTests
- **WRK-006** The application MUST refuse to start when the site configuration or the secrets key is invalid. It MUST start with no provider set up (PRV-002). — tests: ApiStartupTests
- **WRK-007** With `Mailgate:Worker:Enabled` set to false the application MUST accept messages but MUST NOT send them. — tests: ApiStartupTests
- **WRK-008** A message that fails temporarily MUST be retried by the worker per the retry policy until it is sent. — tests: ApiEndToEndTests
- **WRK-009** With SQL Server the application MUST apply its migrations at startup (unless disabled) and the whole path MUST work. — tests: ApiEndToEndTests

## Behaviour and edge cases

- A message waiting for quota is rescheduled by the dispatcher, so the loop does not spin on it.
- The idle and error delays are configuration. Defaults: idle 5 seconds, error 10 seconds.
- Run exactly one application instance until multi-worker behaviour has been tested in production: the claim query
  is safe for several workers, but provider quota counts are only approximately shared.

## Security and privacy notes

Errors passed to the error handler are logged with the exception type and message only, never message content.

## Configuration

`Mailgate:Worker:Enabled` (default true), `Mailgate:Worker:IdleDelaySeconds` (5), `Mailgate:Worker:ErrorDelaySeconds` (10),
`Mailgate:Worker:LeaseTimeoutMinutes` (5), `Mailgate:Retry:BaseDelaySeconds` (60), `Mailgate:Retry:MaxDelaySeconds` (3600),
`Mailgate:Retry:MaxAttempts` (8), `Mailgate:Retention:ContentDays` (7) and `Mailgate:Retention:RowDays` (90) (see admin.md), `Mailgate:ApplyMigrations` (true), `ConnectionStrings:Default` (SQL Server).

## Verification

`DispatchLoopTests` use a scripted dispatcher and a recording delayer. `ApiEndToEndTests` run the real host with
a fake provider and wait for a posted message to be sent. `ApiStartupTests` check the startup refusal.

## Known limitations

- No health endpoint yet.
- The loop processes one message at a time.

## Change log

- 2026-12-04: Initial draft (WRK-001 to WRK-009).
- 2026-12-12: WRK-006: no longer refuses to start without providers (they are set up in the admin interface, provider-setup.md); a missing secrets key stops the start instead.
