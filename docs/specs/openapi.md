# Spec: OpenAPI description

Status: Implemented
ID prefix: OAS
Owner area: src/Mailgate.Api (Program.cs, Endpoints.cs, OpenApiDocumentation.cs); docs/openapi/mailgate.v1.json

## Purpose

Sites in any language should be able to talk to mailgate without reading its source. The API publishes a machine-readable OpenAPI 3
description of the endpoints sites use, from which many tools generate typed clients and documentation.

## Requirements

- **OAS-001** When `Mailgate:OpenApi:Enabled` is true (it is false by default, see access.md ACS-008) the API MUST serve its OpenAPI 3 description as JSON at `/openapi/v1.json`, without an API key, and MUST answer 404 when it is not enabled. — tests: OpenApiTests
- **OAS-002** The description MUST cover exactly `POST /v1/emails` and `GET /v1/emails/{id}`; webhook endpoints MUST NOT appear. — tests: OpenApiTests
- **OAS-003** `POST /v1/emails` MUST be described with its request body (`to`, `cc`, `bcc`, `subject`, `htmlBody`, `textBody`, `replyTo`, `template`, `values`, `attachments`), the optional `Idempotency-Key` header and the answers 202, 400, 401, 413, 422 and 429; `to`, `cc` and `bcc` MUST be described as one address or an array of addresses. — tests: OpenApiTests
- **OAS-004** `GET /v1/emails/{id}` MUST be described with the answers 200 (including the delivery fields), 401, 404 and 429. — tests: OpenApiTests
- **OAS-005** The `X-Api-Key` header MUST be declared as an API-key security scheme and required by both operations. — tests: OpenApiTests
- **OAS-006** Every operation MUST have a stable operation id, a summary and a description, so generated clients get readable method names. — tests: OpenApiTests
- **OAS-007** The description MUST be valid OpenAPI according to Microsoft's OpenAPI reader. — tests: OpenApiTests
- **OAS-008** A copy of the description MUST be kept at `docs/openapi/mailgate.v1.json`, and a test MUST fail when the API changes without the copy being updated. — tests: OpenApiTests

## Behaviour and edge cases

- The committed copy lets people generate a client without running the service. Update it after changing an endpoint with
  `UPDATE_OPENAPI=1 dotnet test tests/Mailgate.Api.Tests --filter OpenApiTests`.
- The 429 answer of the rate limiter has an empty body; 401 and the 400 error list use the standard problem-details format.
- The 202 answer carries the header `Idempotent-Replayed: true` when the idempotency key had been used before (mentioned in the operation text).

## Security and privacy notes

The description contains no secrets: it names the `X-Api-Key` header but no keys, hosts or site names.

## Configuration

`Mailgate:OpenApi:Enabled` (default false). The path is fixed. Only allowed networks can reach it (access.md).

## Verification

`OpenApiTests` fetch the description from the real application in memory, check its content, validate it with Microsoft's reader
and compare it with the committed copy.

## Known limitations

- Only version 1 of the API exists; the document name is `v1`.
- No server address is listed (each deployment has its own); tools ask for it.
- Generators differ; no particular generator's output has been verified.

## Change log

- 2026-12-19: OAS-003 lists `cc`, `bcc`, `attachments` and the 413 answer, and `to` as one address or an array.
- 2026-12-18: OAS-003 lists `template` and `values` (templates.md TPL-004).
- 2026-12-04: Initial spec and implementation (OAS-001 to OAS-008).
- 2026-12-04: Served only when enabled (default off) for the single-owner lock-down (OAS-001).
