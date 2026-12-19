# Spec: Delivery tracking

Status: Implemented
ID prefix: DLV
Owner area: src/Mailgate.Core/Queue (state, ids); src/Mailgate.Infrastructure/Queue (SQL store)

## Purpose

"Sent" only means a provider accepted the message. Providers later report what happened (delivered, bounced, spam
complaint, ...). Delivery tracking remembers the provider's message id when a message is sent, and lets later
provider events update a message's delivery state, so a site can ask what really happened.

## Requirements

- **DLV-001** When a provider accepts a message, the id it returned MUST be saved with the message, and a message that was sent without one MUST still be marked Sent. — tests: MessageDispatcherTests, SqlMessageStoreTests
- **DLV-002** Provider message ids MUST be normalised before they are saved or looked up: surrounding whitespace and angle brackets removed, and empty text treated as no id. — tests: ProviderMessageIdsTests
- **DLV-003** A new delivery state MUST replace the current one only when it is not lower in this order: deferred, soft bounced, delivered, blocked, hard bounced, complained, unsubscribed; a message with no state accepts any. — tests: DeliveryStateTests
- **DLV-004** Applying a delivery state to a message MUST record the state, a short detail and the time, and MUST do nothing when the state would be lowered. — tests: DeliveryTrackingTests
- **DLV-005** The store MUST find a message by provider and provider message id, and report whether the message was not found, updated or left unchanged. — tests: SqlDeliveryStoreTests
- **DLV-006** The store MUST NOT lower a state, even when events arrive out of order or at the same time. — tests: SqlDeliveryStoreTests
- **DLV-008** Each provider report kind MUST map to one delivery state: delivered to Delivered, deferred to Deferred, soft bounce to SoftBounced, hard bounce and invalid address to HardBounced, blocked to Blocked, complaint to Complained, unsubscribed to Unsubscribed. — tests: DeliveryEventKindTests
- **DLV-009** Each recipient MUST have its own delivery state, detail and time. A provider that returns an id per recipient (Mailjet, AhaSend, Emailit) MUST have each id saved with its recipient. A report MUST be applied to the recipient whose address it names (letter case ignored) among the messages its id matches (the message's id or a recipient's own id); a report that names no address of the message is applied to every recipient. The message's own state MUST follow DLV-003 with every report applied to it. — tests: SqlDeliveryStoreTests, MessageDispatcherTests, QueuedMessageRecipientTests
- **DLV-007** A site MUST be able to read its message's delivery state and detail, and MUST NOT see recipient, subject or body. — tests: EmailSubmissionServiceTests, SendApiTests

## Behaviour and edge cases

- Ids are looked up per provider: the same text from two providers is two different messages.
- A later, higher state wins: a "delivered" followed by a hard bounce (late bounce) becomes hard bounced; a "delivered"
  that arrives after a bounce is ignored.
- Repeating the same event is harmless (same state, same result).
- Opens and clicks are not tracked.

## Security and privacy notes

The delivery detail is the provider's short reason with the recipient address removed. It is shortened to 500 characters.

## Configuration

None.

## Verification

Unit tests for the rules and the dispatcher. Integration tests against real SQL Server for the store.

## Known limitations

- Whether each provider's webhook id equals the id its send call returns is not confirmed by their documentation. If it
  does not, delivery states will not attach to messages (suppression still works from the recipient address; see
  suppression.md and webhooks.md).

## Change log

- 2026-12-19: DLV-009 names Emailit among the providers that give each recipient its own id.
- 2026-12-18: New DLV-009: delivery state per recipient, matched by the address in the provider's report.
- 2026-12-04: Initial spec and implementation (DLV-001 to DLV-008).
