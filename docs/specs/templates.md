# Spec: Templates

Status: Implemented
ID prefix: TPL
Owner area: src/Mailgate.Core/Templates; src/Mailgate.Infrastructure/Templates; src/Mailgate.Api/Pages/Admin/Templates; src/Mailgate.Core/Submission

## Purpose

A site's emails often share their wording (a welcome mail, a password reset). Templates keep that wording in mailgate, edited on the
admin Templates pages, so a site sends only the template's name and the values that change (a name, a link). mailgate fills the values
in with its own simple `{{ name }}` placeholders, without a template library (owner's choice, 2026-12-18).

## Requirements

- **TPL-001** A template MUST belong to one site and have a name of 1 to 64 characters from `a-z`, `0-9` and `-`, unique within that site, a subject and an HTML body, a text body or both. The subject MUST be at most 255 characters without control characters and the bodies together at most 256 KB as UTF-8 (the limits of send-api.md API-004). — tests: TemplateAdminTests
- **TPL-002** A placeholder MUST be written `{{name}}`, with optional spaces inside the braces, where the name starts with a letter or `_` followed by letters, digits or `_`, at most 64 characters. A template whose subject or bodies hold `{{` or `}}` that is not part of a placeholder MUST be refused when saved, naming the field. — tests: TemplateRendererTests, TemplateAdminTests
- **TPL-003** Rendering MUST put each value in place of every placeholder with its name: HTML-encoded in the HTML body, as given in the subject and the text body. Text around the placeholders MUST be kept exactly. — tests: TemplateRendererTests
- **TPL-004** `POST /v1/emails` MAY carry `template` (a template name of the calling site) and `values` (a JSON object of at most 50 entries whose names follow TPL-002 and whose values are strings, numbers or booleans; numbers as written, booleans as `true` or `false`). A request with `template` MUST NOT carry `subject`, `htmlBody` or `textBody`, and `values` without `template` MUST be refused; either answers 400 naming the field. — tests: EmailRequestValidatorTests, SendApiTests
- **TPL-005** A `template` the calling site does not have (including another site's template) MUST be refused with 400 naming `template`. A placeholder with no value MUST be refused with 400 naming `values` and listing every missing name; values the template does not use are ignored. — tests: EmailSubmissionServiceTests, SendApiTests
- **TPL-006** The rendered subject and bodies MUST meet the limits of API-004 (a subject of 1 to 255 characters without control characters, a body that is not blank, 256 KB together); otherwise the request MUST be refused with 400 naming `values`. — tests: EmailSubmissionServiceTests
- **TPL-007** A template MUST be rendered when the request is accepted, and the queued message MUST hold the rendered subject and bodies, so changing or removing a template never changes mail that is already queued. — tests: EmailSubmissionServiceTests
- **TPL-008** The admin Templates pages MUST list every template with its site, name and last change, and let the owner create one (choosing its site), change its name, subject and bodies (not its site), and remove one after ticking a confirmation. Each change MUST be recorded in the audit log (`template.created`, `template.updated`, `template.removed`, target `<site>/<name>`), without the subject or bodies. — tests: TemplateAdminTests, AdminTemplatesTests
- **TPL-009** A template's page MUST offer a preview: the owner gives a sample value for each placeholder and sees the rendered subject, the text body and the HTML body as its source text (never rendered as HTML in the admin page). A preview MUST NOT send, store or audit anything. — tests: TemplateAdminTests, AdminTemplatesTests
- **TPL-010** The Templates pages MUST need a signed-in owner and their forms the antiforgery token, like every admin page (admin.md). — tests: AdminTemplatesTests

## Behaviour and edge cases

- Placeholder names are case-sensitive: `{{Name}}` and `{{name}}` are two values.
- A template need not use any placeholder; `values` may then be left out or empty.
- To use a literal `{{` in a template there is no escape; write `{ {` or use an HTML entity in the HTML body (`&#123;&#123;`).
- The message log and `GET /v1/emails/{id}` do not show which template a message used.
- A site that is disabled keeps its templates; they are used again when the site is enabled.

## Security and privacy notes

- Values in the HTML body are HTML-encoded, so a value cannot add markup or scripts. Template text itself is the owner's own HTML.
- The subject comes from the template and is checked again after rendering, so a value cannot add a line break (header injection).
- Values are personal data: they are not logged and not stored apart from the rendered message, which the clean-up erases like any other
  message's content (admin.md ADM-060).
- A site can only use its own templates (TPL-005).
- The preview never shows rendered HTML as HTML: a template's remote images or styles are not loaded in the admin page.

## Configuration

Nothing in configuration.

## Verification

Unit tests drive the renderer, the admin rules and the submission service with in-memory stores; `SqlTemplateStoreTests` run against
SQL Server; `SendApiTests` and `AdminTemplatesTests` run the real pipeline in the test server.

## Known limitations

- No conditions, loops or formatting in placeholders: a value is inserted as it is.
- No version history of a template; the audit log records who changed it and when, not what it said.
- Templates are per site; two sites that want the same wording each need their own copy.

## Change log

- 2026-12-18: First version (TPL-001 to TPL-010), at the owner's request, with the owner's choice of simple `{{name}}` placeholders and no library.
