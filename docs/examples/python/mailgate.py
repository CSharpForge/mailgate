"""A tiny mailgate client for Python 3.9+ (standard library only). Copy this file into your site.

See docs/specs/send-api.md for the API and docs/openapi/mailgate.v1.json for the full description.
"""
import base64
import json
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from typing import List, Optional, Union


class MailgateError(Exception):
    """kind is 'unauthorized', 'rateLimited', 'unavailable' or 'unexpected'."""

    def __init__(self, kind: str, status: Optional[int], message: str):
        super().__init__(message)
        self.kind = kind
        self.status = status


class Mailgate:
    """baseUrl is where mailgate runs (https://mail.example.com/); api_key is this site's key (keep it in an environment variable)."""

    def __init__(self, base_url: str, api_key: str, max_retries: int = 2, retry_delay: float = 0.3, timeout: float = 30):
        if not base_url or not api_key:
            raise ValueError("Mailgate needs base_url and api_key")
        parsed = urllib.parse.urlparse(base_url)
        if parsed.scheme != "https" and parsed.hostname not in ("localhost", "127.0.0.1", "::1"):
            raise ValueError("base_url must use https (plain http is only for localhost), so the API key is not sent in clear text")
        self._root = base_url if base_url.endswith("/") else base_url + "/"
        self._api_key = api_key
        self._max_retries = max_retries
        self._retry_delay = retry_delay
        self._timeout = timeout

    def _call(self, method: str, path: str, body: Optional[dict] = None, idempotency_key: Optional[str] = None):
        """Returns (status, headers, parsed_json_or_None). Retries temporary failures with the same Idempotency-Key."""
        delay = self._retry_delay
        last: Optional[MailgateError] = None
        for attempt in range(1, self._max_retries + 2):
            if attempt > 1:
                time.sleep(delay)
                delay *= 2
            headers = {"X-Api-Key": self._api_key}
            data = None
            if body is not None:
                headers["Content-Type"] = "application/json"
                data = json.dumps({k: v for k, v in body.items() if v is not None}).encode()
            if idempotency_key:
                headers["Idempotency-Key"] = idempotency_key
            request = urllib.request.Request(self._root + path, data=data, headers=headers, method=method)
            try:
                with urllib.request.urlopen(request, timeout=self._timeout) as response:
                    status, response_headers, raw = response.status, response.headers, response.read()
            except urllib.error.HTTPError as error:
                status, response_headers, raw = error.code, error.headers, error.read()
            except (urllib.error.URLError, TimeoutError, ConnectionError):
                last = MailgateError("unavailable", None, f"mailgate could not be reached (attempt {attempt})")
                continue
            if status in (401, 403):
                raise MailgateError("unauthorized", status, "mailgate rejected the API key; check the key and the base URL")
            if status in (429, 500, 502, 503, 504):
                kind = "rateLimited" if status == 429 else "unavailable"
                last = MailgateError(kind, status, f"mailgate answered HTTP {status} (attempt {attempt})")
                continue
            try:
                parsed = json.loads(raw) if raw else None
            except ValueError:
                parsed = None
            return status, response_headers, parsed
        raise last  # type: ignore[misc]

    def send(self, to: Union[str, List[str]], subject: Optional[str] = None, html_body: Optional[str] = None,
             text_body: Optional[str] = None, reply_to: Optional[str] = None, idempotency_key: Optional[str] = None,
             template: Optional[str] = None, values: Optional[dict] = None, cc: Optional[List[str]] = None,
             bcc: Optional[List[str]] = None, attachments: Optional[List[dict]] = None) -> dict:
        """Returns {'kind': 'accepted', 'id', 'replayed'} | {'kind': 'invalid', 'errors'} | {'kind': 'suppressed', 'reason'}.

        With template (one of the site's templates in mailgate) and values, leave out subject and the bodies.
        to is one address or a list; cc and bcc are lists (at most 50 addresses in all). attachments is a list of
        {'filename': 'report.pdf', 'content': b'...', 'content_type': 'application/pdf'} (content_type optional; at most 32 files
        and 10 MB together, with extensions such as pdf, png, jpg, csv, txt, docx, xlsx and zip).

        Raises MailgateError for a rejected key or when mailgate stays unreachable.
        """
        body = {"to": to, "subject": subject, "htmlBody": html_body, "textBody": text_body, "replyTo": reply_to,
                "template": template, "values": values, "cc": cc, "bcc": bcc,
                "attachments": None if not attachments else [
                    {"filename": a["filename"], "contentType": a.get("content_type"),
                     "content": base64.b64encode(a["content"]).decode("ascii")} for a in attachments]}
        status, headers, parsed = self._call("POST", "v1/emails", body, idempotency_key or str(uuid.uuid4()))
        if status == 202 and parsed:
            return {"kind": "accepted", "id": parsed["id"], "replayed": headers.get("Idempotent-Replayed") == "true"}
        if status == 400:
            return {"kind": "invalid", "errors": (parsed or {}).get("errors", {})}
        if status == 422:
            return {"kind": "suppressed", "reason": (parsed or {}).get("reason", "Unknown")}
        raise MailgateError("unexpected", status, f"mailgate gave an unexpected answer (HTTP {status})")

    def status(self, message_id: str) -> Optional[dict]:
        """The message's status (sent? delivered?), or None when mailgate does not know it."""
        status, _, parsed = self._call("GET", f"v1/emails/{urllib.parse.quote(message_id)}")
        if status == 200:
            return parsed
        if status == 404:
            return None
        raise MailgateError("unexpected", status, f"mailgate gave an unexpected answer (HTTP {status})")
