# Spec: ASP.NET Core Identity adapter

Status: Implemented
ID prefix: IDN
Owner area: src/Mailgate.Client.Identity

## Purpose

Sites built on ASP.NET Core Identity already send account emails (confirm address, reset password) through Identity's `IEmailSender`
interfaces. `Mailgate.Client.Identity` implements them on top of the mailgate client, so a site switches to mailgate by changing one
registration line, with no other code changes.

## Requirements

- **IDN-001** `IEmailSender.SendEmailAsync(email, subject, htmlMessage)` MUST send an HTML message to that address through the mailgate client. — tests: MailgateEmailSenderTests
- **IDN-002** When the address is suppressed the sender MUST NOT throw (account flows must not fail or reveal the state of an address) and MUST log a warning without the address. — tests: MailgateEmailSenderTests
- **IDN-003** When mailgate rejects the message as invalid the sender MUST throw a `MailgateException` of kind Rejected naming the fields, not their values. — tests: MailgateEmailSenderTests
- **IDN-004** Errors from the client (unauthorised, unavailable, ...) MUST reach the caller unchanged. — tests: MailgateEmailSenderTests
- **IDN-005** `IEmailSender<TUser>` MUST send the confirmation link, the password reset link and the password reset code to the user's address, with the link or code in the message, HTML-encoded, and a subject saying what the message is for. — tests: MailgateEmailSenderTests
- **IDN-006** `AddMailgateEmailSender` MUST replace an existing `IEmailSender` and register `IEmailSender<TUser>` for any user type. — tests: IdentityRegistrationTests

## Behaviour and edge cases

- `AddMailgateEmailSender()` must be used together with `AddMailgateClient(...)`.
- The generic sender's texts are plain English defaults. Central templates (a later mailgate feature) will replace them.
- A suppressed address means the person will not receive the email; the flow continues as if it had been sent.

## Security and privacy notes

Links and codes are in the message body only. Logs name no address and no link.

## Configuration

None of its own (see client.md).

## Verification

Unit tests with a hand-written fake client; `ClientEndToEndTests` also send through the Identity sender into the real API.

## Known limitations

- English-only default texts, no branding.

## Change log

- 2026-12-04: Initial spec and implementation (IDN-001 to IDN-006).
