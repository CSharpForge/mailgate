#!/usr/bin/env bash
# Builds the real image and runs it with a throwaway SQL Server (and the admin interface on), then checks it works and is locked down.
# Uses its own compose project, port and temporary files; everything is removed at the end. Needs: docker, curl, openssl.
set -euo pipefail

cd "$(dirname "$0")/.."
PROJECT=mailgate-smoke
PORT=18090
IMAGE=mailgate:smoke
WORK=$(mktemp -d)
FAILED=0

compose() { docker compose --project-name "$PROJECT" --env-file "$WORK/.env" "$@"; }

cleanup() {
  compose --profile local-db down --volumes --remove-orphans >/dev/null 2>&1 || true
  docker image rm "$IMAGE" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

check() { # check "description" expected actual
  if [ "$2" = "$3" ]; then echo "  ok   $1"; else echo "  FAIL $1 (expected $2, got $3)"; FAILED=1; fi
}

KEY=$(openssl rand -hex 32)
HASH=$(printf %s "$KEY" | sha256sum | cut -d' ' -f1)
SA_PASSWORD="Aa1!$(openssl rand -hex 12)"

mkdir -p "$WORK/config"
chmod 755 "$WORK" "$WORK/config"
cat > "$WORK/config/mailgate.json" <<JSON
{
  "Mailgate": {
    "Worker": { "Enabled": false },
    "Sites": [ { "Id": "smoke", "DisplayName": "Smoke Site", "ApiKeySha256": "$HASH", "RatePerMinute": 60, "FromAddress": "smoke@example.test" } ]
  }
}
JSON
chmod 644 "$WORK/config/mailgate.json"
cat > "$WORK/.env" <<ENV
MAILGATE_DB_CONNECTION=Server=db;Database=mailgate;User Id=sa;Password=$SA_PASSWORD;TrustServerCertificate=true
MAILGATE_SECRETS_KEY=$(openssl rand -hex 32)
TRUSTED_PROXIES=172.28.0.0/16
MSSQL_SA_PASSWORD=$SA_PASSWORD
MAILGATE_BIND=127.0.0.1:$PORT
MAILGATE_IMAGE=$IMAGE
MAILGATE_CONFIG_DIR=$WORK/config
ENV

echo "Building the image and starting the stack (first run pulls base images)..."
compose --profile local-db up -d --build >/dev/null

echo "Waiting for the container to report healthy..."
for _ in $(seq 1 90); do
  STATUS=$(docker inspect --format '{{.State.Health.Status}}' "${PROJECT}-mailgate-1" 2>/dev/null || echo starting)
  [ "$STATUS" = healthy ] && break
  sleep 2
done
check "container becomes healthy (health check uses /healthz)" healthy "$STATUS"
if [ "$STATUS" != healthy ]; then compose logs mailgate | tail -20; exit 1; fi

BASE=http://127.0.0.1:$PORT
ID=00000000-0000-0000-0000-000000000000
code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }

echo "Behaviour:"
check "GET /healthz answers 200" 200 "$(code $BASE/healthz)"
SEND=$(curl -s -w '\n%{http_code}' -X POST $BASE/v1/emails -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' -H 'Idempotency-Key: smoke-1' \
  -d '{"to":"user@example.test","subject":"Smoke test","textBody":"Hello"}')
check "POST /v1/emails with the site key answers 202" 202 "$(echo "$SEND" | tail -1)"
MSG=$(echo "$SEND" | head -1 | sed -E 's/.*"id":"([^"]+)".*/\1/')
STATUS_BODY=$(curl -s $BASE/v1/emails/$MSG -H "X-Api-Key: $KEY")
check "GET /v1/emails/{id} reports it queued (worker is off in this test)" true "$(echo "$STATUS_BODY" | grep -q '"status":"Queued"' && echo true || echo false)"
REPLAY=$(curl -s -D - -o /dev/null -X POST $BASE/v1/emails -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' -H 'Idempotency-Key: smoke-1' \
  -d '{"to":"user@example.test","subject":"Smoke test","textBody":"Hello"}' | tr -d '\r' | grep -i '^idempotent-replayed' | tr -d ' ')
check "repeating the idempotency key replays the first message" "idempotent-replayed:true" "$(echo "$REPLAY" | tr 'A-Z' 'a-z')"
# Several recipients and a 3 MB file (above the 1 MB limit of every other request), then a body over 15 MB (send-api.md API-017 to API-021).
{ printf '{"to":["user@example.test","two@example.test"],"cc":["copy@example.test"],"subject":"Smoke files","textBody":"Hi","attachments":[{"filename":"a.zip","content":"'
  head -c 3145728 /dev/zero | base64 -w0; printf '"}]}'; } > "$WORK/files.json"
FILES=$(curl -s -w '\n%{http_code}' -X POST $BASE/v1/emails -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' --data-binary @"$WORK/files.json")
check "a message with three recipients and a 3 MB file answers 202" 202 "$(echo "$FILES" | tail -1)"
FILES_ID=$(echo "$FILES" | head -1 | sed -E 's/.*"id":"([^"]+)".*/\1/')
check "its status lists three recipients and no address" "3 false" "$(curl -s $BASE/v1/emails/$FILES_ID -H "X-Api-Key: $KEY" | { read -r body; echo "$(grep -o '"kind"' <<<"$body" | wc -l) $(grep -q '@' <<<"$body" && echo true || echo false)"; })"
head -c 16000000 /dev/zero > "$WORK/big.json"
check "a request over 15 MB answers 413" 413 "$(code -X POST $BASE/v1/emails -H "X-Api-Key: $KEY" -H 'Content-Type: application/json' --data-binary @"$WORK/big.json")"

echo "Lock-down:"
check "no API key answers 401" 401 "$(code $BASE/v1/emails/$ID)"
check "a wrong API key answers 401" 401 "$(code $BASE/v1/emails/$ID -H 'X-Api-Key: wrong')"
check "a forwarding header from an untrusted sender answers 403" 403 "$(code $BASE/v1/emails/$ID -H "X-Api-Key: $KEY" -H 'X-Forwarded-For: 192.168.1.5')"
check "the OpenAPI description is off by default (404)" 404 "$(code $BASE/openapi/v1.json)"
check "a webhook for a provider without a secret answers 404" 404 "$(code -X POST $BASE/webhooks/brevo)"
check "no Server header is sent" "" "$(curl -sI $BASE/healthz | tr -d '\r' | grep -i '^server:' || true)"
check "security headers are present" true "$(curl -sI $BASE/healthz | tr -d '\r' | grep -qi '^x-content-type-options: nosniff' && echo true || echo false)"

echo "Admin interface (on by default, no providers set up):"
# From the host, requests arrive from the Docker network (a private network), which may use plain HTTP. Requests made from inside the container
# (this machine itself) show that the pages and their form tokens work with the read-only filesystem.
inside() { # inside /path : the whole HTTP response, asked for from inside the container
  docker exec "${PROJECT}-mailgate-1" bash -c "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET $1 HTTP/1.0\\r\\nHost: x\\r\\n\\r\\n' >&3 && cat <&3" | tr -d '\r'
}
status_of() { head -1 | cut -d' ' -f2; }
check "plain HTTP from a private network is served (200)" 200 "$(code $BASE/admin/signin)"
check "the sign-in page renders in the read-only container (200)" 200 "$(inside /admin/signin | status_of)"
check "the setup page renders before an owner exists (200)" 200 "$(inside /admin/setup | status_of)"
check "a page that needs a signed-in owner redirects to sign-in (302)" 302 "$(inside /admin/home | status_of)"
check "the message, provider and suppression pages need a signed-in owner (302)" "302 302 302" "$(for page in /admin/messages /admin/providers /admin/suppressions; do inside $page | status_of; done | tr '\n' ' ' | sed 's/ $//')"
check "the admin pages allow no script" true "$(inside /admin/signin | grep -i '^content-security-policy:' | grep -q "style-src 'self'" && echo true || echo false)"
LOGS=$(compose logs mailgate 2>&1 || true)  # read once: a pipe into grep -q can fail under pipefail
check "the one-time setup code is in the log" true "$(grep -Eq '[A-Z2-7]{4}(-[A-Z2-7]{4}){7}' <<<"$LOGS" && echo true || echo false)"
check "it starts with no provider and says mail waits until one is added" true "$(grep -q 'No provider is set up yet' <<<"$LOGS" && echo true || echo false)"

echo "Container:"
check "runs as a non-root user" true "$(docker run --rm --entrypoint id "$IMAGE" -u | grep -qvx 0 && echo true || echo false)"
check "root filesystem is read-only" true "$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}}' "${PROJECT}-mailgate-1")"
check "all capabilities are dropped" "[ALL]" "$(docker inspect --format '{{.HostConfig.CapDrop}}' "${PROJECT}-mailgate-1")"
check "no-new-privileges is set" true "$(docker inspect --format '{{.HostConfig.SecurityOpt}}' "${PROJECT}-mailgate-1" | grep -q 'no-new-privileges' && echo true || echo false)"
check "the image holds no .env or config file" "" "$(docker run --rm --entrypoint sh "$IMAGE" -c 'ls -A /app /config 2>/dev/null | grep -E "^(\.env|mailgate\.json)$"' || true)"
check "the port is published on the chosen address only" "127.0.0.1" "$(docker port "${PROJECT}-mailgate-1" 8080/tcp | head -1 | cut -d: -f1)"

echo
if [ "$FAILED" = 0 ]; then echo "All checks passed."; else
  echo "Some checks FAILED. First error in the log:"
  compose logs mailgate 2>&1 | grep -m1 -A12 -E 'fail:|crit:' || compose logs mailgate 2>&1 | tail -15
  exit 1
fi
