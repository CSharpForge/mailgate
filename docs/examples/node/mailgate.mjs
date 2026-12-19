// A tiny mailgate client for Node 18+ (no dependencies). Copy this file into your site.
// See docs/specs/send-api.md for the API and docs/openapi/mailgate.v1.json for the full description.
import { randomUUID } from 'node:crypto';

export class MailgateError extends Error {
  /** kind: 'unauthorized' | 'rateLimited' | 'unavailable' | 'unexpected' */
  constructor(kind, status, message) {
    super(message);
    this.name = 'MailgateError';
    this.kind = kind;
    this.status = status;
  }
}

/**
 * @param {{ baseUrl: string, apiKey: string, maxRetries?: number, retryDelayMs?: number, timeoutMs?: number }} options
 * baseUrl is where mailgate runs (https://mail.example.com/); apiKey is this site's key (keep it in an environment variable).
 */
export function createMailgate({ baseUrl, apiKey, maxRetries = 2, retryDelayMs = 300, timeoutMs = 30000 }) {
  if (!baseUrl || !apiKey) throw new Error('createMailgate needs baseUrl and apiKey');
  const url = new URL(baseUrl);
  if (url.protocol !== 'https:' && !['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)) {
    throw new Error('baseUrl must use https (plain http is only for localhost), so the API key is not sent in clear text');
  }
  const root = baseUrl.endsWith('/') ? baseUrl : baseUrl + '/';

  // Sends with retries. Every attempt of one call carries the same Idempotency-Key, so a retry after a lost answer
  // returns the original message instead of sending twice.
  async function call(method, path, body, idempotencyKey) {
    let delay = retryDelayMs;
    let last;
    for (let attempt = 1; attempt <= maxRetries + 1; attempt++) {
      if (attempt > 1) {
        await new Promise((resolve) => setTimeout(resolve, delay));
        delay *= 2;
      }
      let response;
      try {
        response = await fetch(root + path, {
          method,
          headers: {
            'X-Api-Key': apiKey,
            ...(body ? { 'Content-Type': 'application/json' } : {}),
            ...(idempotencyKey ? { 'Idempotency-Key': idempotencyKey } : {}),
          },
          body: body ? JSON.stringify(body) : undefined,
          signal: AbortSignal.timeout(timeoutMs),
        });
      } catch {
        last = new MailgateError('unavailable', undefined, `mailgate could not be reached (attempt ${attempt})`);
        continue;
      }
      if (response.status === 401 || response.status === 403) {
        throw new MailgateError('unauthorized', response.status, 'mailgate rejected the API key; check the key and the base URL');
      }
      if ([429, 500, 502, 503, 504].includes(response.status)) {
        last = new MailgateError(response.status === 429 ? 'rateLimited' : 'unavailable', response.status, `mailgate answered HTTP ${response.status} (attempt ${attempt})`);
        continue;
      }
      return response;
    }
    throw last;
  }

  return {
    /**
     * @returns {Promise<{kind:'accepted', id:string, replayed:boolean} | {kind:'invalid', errors:object} | {kind:'suppressed', reason:string}>}
     * Throws MailgateError for a rejected key or when mailgate stays unreachable.
     */
    async send({ to, cc, bcc, subject, htmlBody, textBody, replyTo, template, values, attachments, idempotencyKey }) {
      // With template (one of the site's templates in mailgate) and values, leave out subject and the bodies.
      // to is one address or an array; cc and bcc are arrays (at most 50 addresses in all). attachments is an array of
      // { filename: 'report.pdf', content: <Buffer or Uint8Array>, contentType: 'application/pdf' } (contentType optional;
      // at most 32 files and 10 MB together, with extensions such as pdf, png, jpg, csv, txt, docx, xlsx and zip).
      const files = attachments?.map(({ filename, content, contentType }) =>
        ({ filename, contentType, content: Buffer.from(content).toString('base64') }));
      const response = await call('POST', 'v1/emails', { to, cc, bcc, subject, htmlBody, textBody, replyTo, template, values, attachments: files }, idempotencyKey ?? randomUUID());
      if (response.status === 202) {
        const { id } = await response.json();
        return { kind: 'accepted', id, replayed: response.headers.get('Idempotent-Replayed') === 'true' };
      }
      if (response.status === 400) {
        const problem = await response.json().catch(() => ({}));
        return { kind: 'invalid', errors: problem.errors ?? {} };
      }
      if (response.status === 422) {
        const problem = await response.json().catch(() => ({}));
        return { kind: 'suppressed', reason: problem.reason ?? 'Unknown' };
      }
      throw new MailgateError('unexpected', response.status, `mailgate gave an unexpected answer (HTTP ${response.status})`);
    },

    /** The message's status (sent? delivered?), or null when mailgate does not know it. */
    async status(id) {
      const response = await call('GET', `v1/emails/${encodeURIComponent(id)}`);
      if (response.status === 200) return response.json();
      if (response.status === 404) return null;
      throw new MailgateError('unexpected', response.status, `mailgate gave an unexpected answer (HTTP ${response.status})`);
    },
  };
}
