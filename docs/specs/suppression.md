# Spec: Suppression list

Status: Implemented
ID prefix: SUP
Owner area: src/Mailgate.Core/Suppression; src/Mailgate.Infrastructure/Suppression; dispatcher and API checks

## Purpose

Mailing an address that bounced for good, marked a message as spam or unsubscribed hurts the sending reputation of every
site and every provider. The suppression list remembers such addresses, shared by all sites, and mailgate refuses to send
to them.

## Requirements

- **SUP-001** Addresses MUST be compared without regard to case or surrounding spaces. — tests: SuppressionAddressTests, SqlSuppressionListTests
- **SUP-002** A hard bounce, an invalid address, a spam complaint and an unsubscribe MUST add the address to the list; a soft bounce, a deferral, a delivery and a provider block MUST NOT. — tests: SuppressionPolicyTests
- **SUP-003** Adding an address that is already listed MUST keep the existing entry (the first reason and time) and MUST NOT fail. — tests: SqlSuppressionListTests
- **SUP-004** Entries MUST be stored with their reason, source and time and still be there after a restart; an address that is not listed MUST give no entry. — tests: SqlSuppressionListTests
- **SUP-005** Several additions of the same address at the same time MUST NOT fail or create duplicates. — tests: SqlSuppressionListTests
- **SUP-006** Before sending, the dispatcher MUST check the recipient. A suppressed recipient MUST NOT be sent to, MUST NOT use any provider's quota, and the message MUST end as Suppressed with the reason. — tests: MessageDispatcherTests, SqlMessageStoreTests
- **SUP-007** A request whose recipient is suppressed (with several recipients: every `to` address, SUP-008) MUST be refused with HTTP 422 naming the reason, and nothing MUST be queued. — tests: EmailSubmissionServiceTests, SendApiTests
- **SUP-008** With several recipients (send-api.md API-017), each address MUST be checked on its own, at submission and again before sending: a suppressed address MUST be left out of the message and marked suppressed in its status, MUST NOT count against any quota, and only when no `to` address is left MUST the whole message end as Suppressed (at submission: 422). — tests: EmailSubmissionServiceTests, MessageDispatcherTests

## Behaviour and edge cases

- The list is global: a hard bounce found by one site's message protects every site.
- Addresses are not rewritten beyond trimming and lower-casing (no Gmail dot or plus-tag rules).
- A message queued before an address was suppressed is caught by the dispatcher check (SUP-006).
- Provider blocks (for example a provider's own block list) are shown as a delivery state but do not suppress, because
  another provider may still deliver.
- Removing an entry (a false positive) is done directly in the database for now (`DELETE FROM Suppressions WHERE Address = '...'`);
  the admin UI will offer it later.

## Security and privacy notes

The list holds email addresses. Sites cannot read or change it; they only learn that a recipient is suppressed and why when
they try to send to it.

## Configuration

None.

## Verification

Unit tests for the policy, the address rule, the dispatcher and the submission service. Integration tests against real
SQL Server for the store.

## Known limitations

- No way to add or remove entries over the API yet.
- Soft bounces never suppress, even when repeated.

## Change log

- 2026-12-18: New SUP-008: suppression is checked per recipient; a message ends as Suppressed only when no To address is left.
- 2026-12-04: Initial spec and implementation (SUP-001 to SUP-007).
