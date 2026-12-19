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
- **API-004** Each address in `to` (and in `cc` and `bcc`, API-017) MUST be one plain address (no display name, no whitespace or control characters, at most 320 characters). Unless the request uses a template (templates.md TPL-004), `subject` MUST be 1 to 255 characters with no control characters and at least one of `htmlBody` and `textBody` MUST be present. The bodies together MUST NOT exceed 256 KB as UTF-8. `replyTo`, when given, MUST be a valid address. — tests: EmailRequestValidatorTests
- **API-005** The From name MUST be the site's display name. A request MUST NOT be able to set it. — tests: EmailSubmissionServiceTests
- **API-006** `GET /v1/emails/{id}` MUST return the status, attempts, provider, sent time and last error of the calling site's own message, and MUST NOT return the recipient, subject or body. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-007** `GET /v1/emails/{id}` for an unknown message or another site's message MUST answer 404. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-008** A request `replyTo` MUST replace the site's default Reply-To. — tests: EmailSubmissionServiceTests
- **API-009** The service MUST hold no message content in its responses other than the id and status fields above. — tests: SendApiTests
- **API-012** `POST /v1/emails` MAY carry an `Idempotency-Key` header (1 to 128 visible ASCII characters, scoped to the calling site). A request whose key the site has already used MUST return 202 with the original message id and the header `Idempotent-Replayed: true`, and MUST queue nothing. — tests: SendApiTests, EmailSubmissionServiceTests
- **API-013** An invalid `Idempotency-Key` MUST get 400 naming `idempotencyKey`. — tests: SendApiTests, IdempotencyKeysTests
- **API-014** Two requests with the same new key at the same moment MUST end with one queued message, both answers carrying its id. — tests: SqlMessageStoreTests, EmailSubmissionServiceTests
- **API-011** A request whose every `to` address is suppressed MUST get 422 with the reason of the first one (see suppression.md SUP-007 and API-020). — tests: SendApiTests
- **API-015** A queued message MUST carry its site's From address. A request MUST NOT be able to set it. — tests: EmailSubmissionServiceTests, SqlMessageStoreTests
- **API-016** A request from a site without a From address MUST get 400 with an error naming `from` that says the site needs a From address on the admin Sites page, and nothing MUST be queued (sites.md SIT-010). — tests: EmailSubmissionServiceTests, SendApiTests
- **API-017** `to` MAY be one address or an array of addresses, and `cc` and `bcc` MAY each be an array of addresses (one address is also accepted). There MUST be at least one `to` address and at most 50 addresses in all, every one a plain address as API-004 says, and no address twice in the message (letter case ignored); otherwise 400 naming `to`, `cc`, `bcc` or `recipients` (the total). — tests: EmailRequestValidatorTests, SendApiTests
- **API-018** `attachments` MAY be an array of at most 32 files, each `{filename, contentType, content}` with `content` in base64 (standard alphabet, padded) and not empty. The files together MUST be at most 10 MB (10,485,760 bytes) once decoded. `filename` MUST be 1 to 255 characters without control characters, `/`, `\` or `:`, not start with a dot, and end in an extension of the allowed list below (letter case ignored). `contentType`, when given, MUST be a `type/subtype` media type of at most 127 characters; when left out it is `application/octet-stream`. Otherwise 400 naming `attachments` and the file's position. — tests: EmailRequestValidatorTests, SendApiTests
- **API-019** A request MUST be refused with 413 when its body is larger than 15 MB (`POST /v1/emails` only; every other endpoint keeps the 1 MB limit, ACS). — tests: RequestSizeTests
- **API-020** Suppressed addresses (suppression.md) MUST be left out of the message and kept in its status as suppressed. Only when no `to` address is left MUST the request be refused with 422 as API-011 says. — tests: EmailSubmissionServiceTests, SendApiTests
- **API-021** `GET /v1/emails/{id}` MUST add `recipients`: one entry per address in the order of the request (`to`, then `cc`, then `bcc`), each with its `kind`, whether it was `suppressed`, and its own `delivery`, `deliveryDetail` and `deliveryUpdatedAt` (delivery.md DLV-009); it MUST NOT contain the addresses. The message's own delivery fields keep their meaning. — tests: EmailSubmissionServiceTests, SendApiTests
- **API-010** The status response MUST include `delivery` and `deliveryDetail` (null until a provider reports something). — tests: SendApiTests

## Behaviour and edge cases

- 202 means "accepted into the queue", not "delivered". Poll the GET endpoint or wait for webhooks (later feature).
- A site exceeding its per-minute rate gets 429 (see sites.md SIT-005).
- Error bodies use the standard problem-details format; the 400 body contains an `errors` object keyed by field name.
- A replay returns the original message whatever the new body says (the body is not compared). Use a new key for a new message.
- Every recipient sees the To and CC addresses, never the BCC ones. Send separate requests for separate messages.
- Allowed attachment extensions (Brevo's list, the strictest of the providers; Resend refuses none of them): xlsx, xls, ods, docx, docm,
  doc, csv, pdf, txt, gif, jpg, jpeg, png, tif, tiff, rtf, bmp, cgm, css, shtml, html, htm, zip, xml, ppt, pptx, tar, ez, ics, mobi, msg,
  pub, eps, odt, mp3, m4a, m4v, wma, ogg, flac, wav, aif, aifc, aiff, mp4, mov, avi, mkv, mpeg, mpg, wmv, pkpass, xlsm.
- The limits are the smallest of the five providers' (checked in their API documentation on 2026-12-18): 50 addresses (Resend's `to`
  and AhaSend's conversation messages), 32 files (Maileroo) and 10 MB of files (Mailjet allows 15 MB for the whole request, base64
  included), so every provider can send every message.

## Security and privacy notes

Header injection is prevented by rejecting control characters in `to`, `replyTo` and `subject`. Provider error text
shown in `lastError` is the adapter's short reason and contains no message content.

## Configuration

See sites.md and worker.md.

## Verification

Unit tests for validation and submission. `SendApiTests` run the real pipeline through an in-memory test server.

## Known limitations

- Templates are in templates.md. No inline images (`cid:`), and no per-recipient wording: every recipient gets the same message.
- A request of 15 MB with a 256 KB HTML body full of characters that JSON must escape could pass Mailjet's 15 MB limit; mailgate does not
  measure the provider's request.

## Change log

- 2026-12-18: API-004 and API-011 reworded for several addresses. New API-017 to API-021 at the owner's request: several To, CC and BCC addresses, attachments, the per-recipient status, and the larger request size they need.
- 2026-12-18: API-004 reworded: a request may name a template instead of giving a subject and bodies (templates.md TPL-004).
- 2026-12-13: API-015 reworded and API-016 added at the owner's request: there is no shared From address, so a site without its own cannot send.
- 2026-12-04: Initial draft (API-001 to API-009).
- 2026-12-04: Added API-012 to API-014 (idempotency key, so clients can retry safely).
- 2026-12-04: Added API-011 (suppressed recipients).
- 2026-12-04: Added API-010 (delivery fields in the status response).
- 2026-12-12: Added API-015 (the site's own From address travels with each message).
