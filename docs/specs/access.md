# Spec: Access control (single owner)

Status: Implemented
ID prefix: ACS
Owner area: src/Mailgate.Core/Access; src/Mailgate.Api (middleware, start-up, Program.cs)

## Purpose

Mailgate has one user: its owner, through the owner's own sites. Nobody else needs to reach it, except the email providers calling
the webhook URLs. So the service is closed by default: the site API answers only callers from the owner's networks, optional
documentation is off, nothing is advertised, and a misconfigured reverse proxy cannot silently open it to the internet.

## Requirements

- **ACS-001** Every request except `/webhooks/*` MUST be refused with HTTP 403 and an empty body when the caller's address is not in the allowed networks. This check MUST come before any API key is looked at. — tests: AccessControlTests
- **ACS-002** With no networks configured, the allowed networks MUST be loopback, link-local and the private ranges only: `127.0.0.0/8`, `::1/128`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `169.254.0.0/16`, `fc00::/7`, `fe80::/10`. — tests: NetworkAllowListTests, AccessControlTests
- **ACS-003** `Mailgate:Access:AllowedNetworks` (CIDR ranges or single addresses, IPv4 or IPv6) MUST replace the default list. An IPv4 address that arrives as IPv4-mapped IPv6 MUST be treated as the IPv4 address. A caller with no network address (a local socket) MUST be treated as local. — tests: NetworkAllowListTests, AccessControlTests
- **ACS-004** An invalid network entry MUST stop the application from starting, with a message naming the setting and the entry. — tests: NetworkAllowListTests, ApiStartupTests
- **ACS-005** Forwarding headers MUST be honoured only from `Mailgate:Access:TrustedProxies` (the reverse proxy). The caller's address is then the forwarded one. From anyone else, a request that carries a forwarding header (`X-Forwarded-For`, `X-Forwarded-Proto`, `X-Forwarded-Host`, `Forwarded`, `X-Real-IP`) MUST be refused with 403 like ACS-001, so a proxy that is in front but not trusted, or a spoofed header, can never make a request look local. — tests: AccessControlTests
- **ACS-006** Any forwarding header left over after the trusted proxy's own entry was taken (a longer chain) MUST be refused with 403. — tests: AccessControlTests
- **ACS-007** Opening the API to all networks (a range of `0.0.0.0/0` or `::/0`) MUST be possible only by listing it explicitly, and MUST log a warning at start-up. — tests: NetworkAllowListTests
- **ACS-008** The OpenAPI description MUST be served only when `Mailgate:OpenApi:Enabled` is true (default false), and then only to allowed networks. — tests: OpenApiTests, AccessControlTests
- **ACS-009** Every response MUST carry `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, `X-Frame-Options: DENY` and a `Content-Security-Policy` that allows nothing, and MUST NOT carry a `Server` header. — tests: AccessControlTests
- **ACS-011** A site MAY be bound to its own networks (addresses or CIDR ranges; written as `Mailgate:Sites:N:AllowedNetworks` for the first-start seed, then kept with the stored site). A request with that site's key from anywhere else MUST be treated exactly like an unknown key (HTTP 401, nothing revealed) and MUST count as an unauthenticated request for rate limiting. — tests: SiteNetworkBindingTests
- **ACS-012** Such a refusal MUST be logged with the site id and the caller's address (never the key), so a leaked key being tried is visible. — tests: SiteNetworkBindingTests
- **ACS-013** An invalid entry in a site's networks MUST stop the application from starting, naming the site and the entry. — tests: SiteNetworkBindingTests
- **ACS-010** A refused request MUST be logged with the caller's address and the reason, and MUST NOT log headers, keys or bodies. — tests: AccessControlTests

## Behaviour and edge cases

- **Behind Nginx Proxy Manager (or any reverse proxy)**: the proxy's address is private, so without ACS-005 the private-network default would
  let the whole internet through. Set `Mailgate:Access:TrustedProxies` to the proxy's address (for example `172.18.0.2` or its Docker
  network range). Without it, proxied requests are refused (403) rather than guessed at.
- **Webhooks** (`/webhooks/*`) are the only public door, because providers call them from the internet. They are not behind the
  network check but are verified by a secret or a signature (see webhooks.md) and rate limited per caller address.
- A site on another network (for example a VPS) needs its address or range added to `AllowedNetworks`.
- Refused requests get no explanation, so a scanner learns nothing about what is behind the address.
- Because the check runs for every path, unknown paths also answer 403 to outsiders, not 404.

## Security and privacy notes

Who can reach what: the site API (`/v1/*`) never needs to be public. Keep it on the private network (LAN or VPN) and bind each key to its site's own address (ACS-011), so a leaked key is useless anywhere else. Only `/webhooks/*` must be reachable from the internet, because the email providers call it; an attacker can do nothing there without a provider's secret or signature, and is rate limited per address.

Defence in depth: this network check comes in addition to the per-site API keys (stored hashed), per-site rate limits and the
webhook verification. Do not expose mailgate directly to the internet: put it behind the reverse proxy, publish only `/webhooks/*` to the
public, and keep everything else on the private network (the proxy can enforce the same split with an access list).

## Configuration

- `Mailgate:Access:AllowedNetworks`: list of CIDR ranges or addresses. Default: see ACS-002.
- `Mailgate:Access:TrustedProxies`: list of the reverse proxy's addresses or ranges. Default: none (forwarding headers are refused).
- `Mailgate:OpenApi:Enabled`: default false.

## Verification

`NetworkAllowListTests` for the address matching; `AccessControlTests` through the real HTTP pipeline with a simulated caller address;
`ApiStartupTests` for the refusal to start.

## Known limitations

- No authentication beyond the API keys: there is no admin interface yet. When one is added it must have a single owner account with a
  strong password and second factor, and sit behind the same network check.
- Webhook calls are not restricted by source address (providers do not all publish theirs); they rely on their secret or signature.
- No automatic blocking of repeated bad keys beyond the rate limit.

## Change log

- 2026-12-04: Initial spec and implementation (ACS-001 to ACS-010).
- 2026-12-04: Added per-site network binding (ACS-011 to ACS-013).
