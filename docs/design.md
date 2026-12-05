# Design (draft)

## Goal

One service that all of a person's sites call to send email, so providers, templates and bounce handling live in one place.

## Request flow

1. A site calls `POST /v1/emails` with `X-Api-Key`.
2. The gateway checks the key, the site's allowed From domain, its rate limit and the suppression list.
3. The message is stored and queued.
4. A background worker sends it through the configured provider adapter, retrying with backoff.
5. The provider reports delivered, bounced or spam events to a webhook. The gateway updates the message status and the suppression list.

## Core pieces

- `IEmailProvider`: one method to send a message, one to parse provider webhook events.
- Per-site config: allowed From domain, hashed API key, rate limit, allowed templates.
- Suppression list: hard bounces, spam complaints, unsubscribes, provider blocks.

## Open questions

- Brevo: how many sender domains per plan, and whether a send requires the recipient to be a Brevo contact.
- Final stack choice.

Specs for each feature go in `docs/specs/` and are kept in sync with the code.
