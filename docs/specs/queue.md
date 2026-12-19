# Spec: Message queue and dispatcher

Status: Implemented
ID prefix: QUE
Owner area: src/Mailgate.Core/Queue (dispatch logic); src/Mailgate.Infrastructure/Queue (SQL Server store)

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
- **QUE-008** An exception from a provider, including a timeout, MUST be handled as a temporary failure; only a cancellation requested by the caller (shutdown) MUST propagate. — tests: MessageDispatcherTests
- **QUE-009** Only successful sends MUST count against a provider's quota. — tests: MessageDispatcherTests
- **QUE-010** If rotation selects a provider that has no adapter registered, the dispatcher MUST fail with a configuration error instead of skipping the message. — tests: MessageDispatcherTests
- **QUE-011** The retry delay MUST double with each attempt, starting at the base delay and never exceeding the maximum delay. — tests: RetryPolicyTests
- **QUE-012** A message MUST stop being retried once its attempt count reaches the policy's maximum. — tests: RetryPolicyTests
- **QUE-013** The retry policy MUST reject a non-positive base delay, a maximum below the base, and fewer than one attempt. — tests: RetryPolicyTests

Persistence (SQL Server):

- **QUE-020** An enqueued message MUST be stored with all its fields and still be there when read through a new database connection (it survives a restart). — tests: SqlMessageStoreTests
- **QUE-021** Claiming MUST return the oldest due message and mark it Sending, MUST ignore messages that are not yet due, and MUST return nothing when none is due. — tests: SqlMessageStoreTests
- **QUE-022** A message MUST be handed to only one caller, even when many callers claim at the same time, and no message may be lost. — tests: SqlMessageStoreTests
- **QUE-023** A message stuck in Sending for longer than the lease timeout (a worker crashed) MUST become claimable again, and MUST NOT before the lease timeout. — tests: SqlMessageStoreTests
- **QUE-024** Marking a message sent, rescheduling it or failing it MUST be saved, with provider, attempts, next attempt time and error as given. — tests: SqlMessageStoreTests
- **QUE-025** Recording an outcome for a message that does not exist MUST fail. — tests: SqlMessageStoreTests
- **QUE-026** A message MUST be readable by its id, and an unknown id MUST give nothing. — tests: SqlMessageStoreTests
- **QUE-029** A message MUST be findable by site and idempotency key, and a second message with the same site and key MUST be refused by the store with a duplicate-key error. — tests: SqlMessageStoreTests
- **QUE-028** A message MUST be markable as Suppressed with a reason, and a Suppressed message MUST NOT be claimed again. — tests: SqlMessageStoreTests
- **QUE-030** A message MUST record when it reached a final state (Sent, Failed or Suppressed), as given by the caller, and MUST NOT have such a time while Queued or Sending; a provider's later delivery report MUST NOT change it. The clean-up in admin.md (ADM-060 to ADM-065) counts from this time. — tests: QueuedMessageFinishTests, SqlMessageStoreTests, SqlMessageRetentionTests
- **QUE-027** Marking a message sent MUST also save the provider message id when there is one. — tests: SqlMessageStoreTests
- **QUE-031** A Failed message that is not a test (PRV-025) and whose content was not erased (ADM-060) MUST be able to go back into the queue: Queued, no attempts, due at once, no provider, no finish time and the note "Sent again by the owner.", keeping its id, site, content and idempotency key. Any other message MUST be left as it is. Putting one back MUST be a single conditional change, so two requests at once put it back only once. — tests: QueuedMessageRequeueTests, SqlMessageRequeueTests
- **QUE-032** Putting back many MUST take only the messages QUE-031 allows that match the given message-log filters (ADM-021), oldest first, at most the given number, and MUST return how many it put back. — tests: SqlMessageRequeueTests
- **QUE-033** A queued message MUST keep every recipient (address, kind and position) and every attachment (file name, content type and content) until it is sent, and the worker MUST send them all. — tests: SqlMessageStoreTests, MessageDispatcherTests
- **QUE-034** When a message's content is erased (admin.md ADM-060) its attachments MUST be deleted too; its recipients stay until the message is deleted. — tests: SqlMessageRetentionTests

## Behaviour and edge cases

- Attempts count real failures only. Waiting for quota (QUE-004) and quota errors (QUE-003) are not failures.
- A quota error from one provider does not delay the message: the next provider is tried in the same pass.
- Error text stored on a message is the provider's short detail or the exception type and message. Message bodies and
  recipients are never put into the error text.
- Claiming skips rows another worker is claiming at that moment, so a claim can return nothing while due messages
  remain. The worker simply polls again.
- Failed messages stay stored for the owner to inspect; nothing is deleted by the dispatcher.

## Security and privacy notes

Queued messages contain recipient addresses and bodies. They are stored only in the database, never logged. The
dispatcher logs ids and outcomes, not content.

## Configuration

Retry policy: base delay, maximum delay, maximum attempts (defaults to be chosen with the host application).
Lease timeout: how long a message may stay in Sending before another worker may take it. It must be longer than the
slowest provider call.

## Verification

Unit tests with a fake clock, an in-memory work queue and scripted providers in `tests/Mailgate.Core.Tests/Queue`.
SQL Server persistence is verified by integration tests against a real SQL Server container
(`tests/Mailgate.Infrastructure.Tests`).

## Known limitations

- A message that was actually sent but whose worker crashed before saving "Sent" is sent again after the lease
  expires (at-least-once delivery). Providers do not offer a way to prevent this for free.
- One message is processed per call; the loop that calls it is in worker.md.

## Change log

- 2026-12-18: New QUE-033 and QUE-034: messages keep several recipients and their attachments; retention erases attachments with the content.
- 2026-12-18: New QUE-031 and QUE-032, at the owner's request: failed messages can be put back in the queue from the message log (admin.md ADM-075, ADM-076).
- 2026-12-04: Initial draft with dispatcher and retry policy requirements (QUE-001 to QUE-013).
- 2026-12-04: Added SQL Server persistence requirements (QUE-020 to QUE-025).
- 2026-12-04: Added read by id (QUE-026) for the status endpoint.
- 2026-12-04: Added QUE-029 (idempotency key lookup and uniqueness).
- 2026-12-04: Added QUE-028 (Suppressed status; see suppression.md).
- 2026-12-04: Added QUE-027 (provider message id on sent).
- 2026-12-04: QUE-008 now covers provider timeouts (they were rethrown as cancellations before).
- 2026-12-05: Added QUE-030 (the time a message finished) for the retention job; marking a message Failed or Suppressed now takes that time.
