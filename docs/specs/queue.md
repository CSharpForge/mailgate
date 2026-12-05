# Spec: Message queue and dispatcher

Status: Draft
ID prefix: QUE
Owner area: src/Mailgate.Core/Queue (dispatch logic); persistence in src/Mailgate.Infrastructure (later)

## Purpose

Sites hand mailgate a message and move on. The queue stores each message until a provider has accepted it.
The dispatcher takes one due message at a time, asks provider rotation (see provider-rotation.md) which provider to
use, sends it, and records the outcome. It retries temporary failures with a growing delay, fails permanent ones,
and waits for the next quota reset when every provider is used up, so nothing is dropped.

## Requirements

Dispatcher and retry policy:

- **QUE-001** When no message is due, processing MUST do nothing and report Idle. — tests: MessageDispatcherTests
- **QUE-002** A due message MUST be sent through the provider chosen by rotation, usage MUST be recorded for that provider, and the message MUST be marked Sent with the provider's name. — tests: MessageDispatcherTests
- **QUE-003** When a provider reports a quota or rate-limit error, the dispatcher MUST tell rotation, then try the next provider for the same message without using up a retry attempt. — tests: MessageDispatcherTests
- **QUE-004** When every provider is used up, the message MUST stay queued, be rescheduled to the time the earliest quota resets, and keep its attempt count. — tests: MessageDispatcherTests
- **QUE-005** A temporary failure MUST add one attempt and reschedule the message after the retry policy's delay. — tests: MessageDispatcherTests
- **QUE-006** When a temporary failure uses up the last allowed attempt, the message MUST be marked Failed with the error. — tests: MessageDispatcherTests
- **QUE-007** A permanent failure MUST mark the message Failed immediately. — tests: MessageDispatcherTests
- **QUE-008** An exception from a provider MUST be handled as a temporary failure. — tests: MessageDispatcherTests
- **QUE-009** Only successful sends MUST count against a provider's quota. — tests: MessageDispatcherTests
- **QUE-010** If rotation selects a provider that has no adapter registered, the dispatcher MUST fail with a configuration error instead of skipping the message. — tests: MessageDispatcherTests
- **QUE-011** The retry delay MUST double with each attempt, starting at the base delay and never exceeding the maximum delay. — tests: RetryPolicyTests
- **QUE-012** A message MUST stop being retried once its attempt count reaches the policy's maximum. — tests: RetryPolicyTests
- **QUE-013** The retry policy MUST reject a non-positive base delay, a maximum below the base, and fewer than one attempt. — tests: RetryPolicyTests

## Behaviour and edge cases

- Attempts count real failures only. Waiting for quota (QUE-004) and quota errors (QUE-003) are not failures.
- A quota error from one provider does not delay the message: the next provider is tried in the same pass.
- Error text stored on a message is the provider's short detail or the exception type and message. Message bodies and
  recipients are never put into the error text.
- Failed messages stay stored for the owner to inspect; nothing is deleted by the dispatcher.

## Security and privacy notes

Queued messages contain recipient addresses and bodies. They are stored only in the database, never logged. The
dispatcher logs ids and outcomes, not content.

## Configuration

Retry policy: base delay, maximum delay, maximum attempts (defaults to be chosen with the host application).

## Verification

Unit tests with a fake clock, an in-memory work queue and scripted providers in `tests/Mailgate.Core.Tests/Queue`.
SQL Server persistence has its own requirements and integration tests once written.

## Known limitations

- Persistence, claiming under concurrency and recovery of messages stuck in Sending after a crash are not
  specified or built yet.
- One message is processed per call; the background worker loop that calls it is not built yet.

## Change log

- 2026-12-04: Initial draft with dispatcher and retry policy requirements (QUE-001 to QUE-013).
