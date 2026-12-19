# Spec: Send API

Status: Implemented
ID prefix: API
Owner area: src/Mailgate.Core/Submission; src/Mailgate.Api (endpoints)

## Purpose

The HTTP interface that sites use to hand mailgate a message and to check what happened to it.

## Requirements

- **API-001** `POST /v1/emails` with a valid key and request MUST answer 202 with the message id and status Queued, and the message MUST be queued for that site. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-002** A request without a valid `X-Api-Key` MUST get 401 and queue nothing. — tests: SendApiTests
- **API-003** An invalid request MUST get 400 listing each invalid field, and queue nothing. — tests: SendApiTests, EmailRequestValidatorTests
- **API-004** `to` MUST be one plain address (no display name, no whitespace or control characters, at most 320 characters). Unless the request uses a template (templates.md TPL-004), `subject` MUST be 1 to 255 characters with no control characters and at least one of `htmlBody` and `textBody` MUST be present. The bodies together MUST NOT exceed 256 KB as UTF-8. `replyTo`, when given, MUST be a valid address. — tests: EmailRequestValidatorTests
- **API-005** The From name MUST be the site's display name. A request MUST NOT be able to set it. — tests: EmailSubmissionServiceTests
- **API-006** `GET /v1/emails/{id}` MUST return the status, attempts, provider, sent time and last error of the calling site's own message, and MUST NOT return the recipient, subject or body. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-007** `GET /v1/emails/{id}` for an unknown message or another site's message MUST answer 404. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-008** A request `replyTo` MUST replace the site's default Reply-To. — tests: EmailSubmissionServiceTests
- **API-009** The service MUST hold no message content in its responses other than the id and status fields above. — tests: SendApiTests
- **API-012** `POST /v1/emails` MAY carry an `Idempotency-Key` header (1 to 128 visible ASCII characters, scoped to the calling site). A request whose key the site has already used MUST return 202 with the original message id and the header `Idempotent-Replayed: true`, and MUST queue nothing. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-013** An invalid `Idempotency-Key` MUST get 400 naming `idempotencyKey`. — tests: SendApiTests, IdempotencyKeysTests
- **API-014** Two requests with the same new key at the same moment MUST end with one queued message, both answers carrying its id. — tests: SqlMessageStoreTests, EmailSubmissionServiceTests
- **API-011** A request to a suppressed recipient MUST get 422 with the reason (see suppression.md SUP-007). — tests: SendApiTests
- **API-015** A queued message MUST carry its site's From address. A request MUST NOT be able to set it. — tests: EmailSubmissionServiceTests, SqlMessageStoreTests
- **API-016** A request from a site without a From address MUST get 400 with an error naming `from` that says the site needs a From address on the admin Sites page, and nothing MUST be queued (sites.md SIT-010). — tests: EmailSubmissionServiceTests, SendApiTests
- **API-010** The status response MUST include `delivery` and `deliveryDetail` (null until a provider reports something). — tests: SendApiTests

## Behaviour and edge cases

- 202 means "accepted into the queue", not "delivered". Poll the GET endpoint or wait for webhooks (later feature).
- A site exceeding its per-minute rate gets 429 (see sites.md SIT-005).
- Error bodies use the standard problem-details format; the 400 body contains an `errors` object keyed by field name.
- A replay returns the original message whatever the new body says (the body is not compared). Use a new key for a new message.
- One recipient per request. Send several requests for several recipients.

## Security and privacy notes

Header injection is prevented by rejecting control characters in `to`, `replyTo` and `subject`. Provider error text
shown in `lastError` is the adapter's short reason and contains no message content.

## Configuration

See sites.md and worker.md.

## Verification

Unit tests for validation and submission. `SendApiTests` run the real pipeline through an in-memory test server.

## Known limitations

- No attachments, CC/BCC or multiple recipients yet. Templates are in templates.md.

## Change log

- 2026-12-18: API-004 reworded: a request may name a template instead of giving a subject and bodies (templates.md TPL-004).
- 2026-12-13: API-015 reworded and API-016 added at the owner's request: there is no shared From address, so a site without its own cannot send.
- 2026-12-04: Initial draft (API-001 to API-009).
- 2026-12-04: Added API-012 to API-014 (idempotency key, so clients can retry safely).
- 2026-12-04: Added API-011 (suppressed recipients).
- 2026-12-04: Added API-010 (delivery fields in the status response).
- 2026-12-12: Added API-015 (the site's own From address travels with each message).
