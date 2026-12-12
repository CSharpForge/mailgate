# Spec: Operations (container, configuration, health)

Status: Implemented
ID prefix: OPS
Owner area: Dockerfile, docker-compose.yml, deploy/, src/Mailgate.Api (Program.cs, Health.cs)

## Purpose

How mailgate is built into a container, configured and checked while running, on the owner's Docker host behind Nginx Proxy Manager.

## Requirements

- **OPS-001** `GET /healthz` MUST answer 200 `{"status":"ok"}` when the database answers, and 503 `{"status":"unavailable"}` when it does not, with no further detail. It is subject to the network check (access.md) and is not in the OpenAPI description. — tests: HealthTests
- **OPS-002** An optional JSON configuration file (default `/config/mailgate.json`, changeable with `Mailgate:ConfigFile`) MUST be read at start-up; environment variables and user-secrets MUST override it. A missing file at the default path MUST be fine; a missing file at a path that was set explicitly MUST stop start-up naming the setting. — tests: ConfigurationFileTests
- **OPS-003** `Mailgate:Access:AllowedNetworks` and `Mailgate:Access:TrustedProxies` MUST accept either indexed entries or one value separated by commas, semicolons or spaces (convenient for an environment variable), and an empty value MUST mean "not set". — tests: AccessControlTests
- **OPS-004** The image MUST build from the repository alone, run as a non-root user, listen on plain HTTP port 8080 only, and contain no secrets or site configuration. — tests: manual
- **OPS-005** The compose file MUST start mailgate with a read-only filesystem, all Linux capabilities dropped, `no-new-privileges`, bounded memory, rotated logs and its port published only on the address given in `.env` (default: this host's loopback); it MUST refuse to start when a required setting is missing, saying which. — tests: manual
- **OPS-006** The container health check MUST use `/healthz`, so the host sees whether mailgate and its database are working. — tests: manual
- **OPS-007** A smoke test script MUST build the image, start the stack with a throwaway database and the admin interface on, wait until healthy, send a message through the API, read its status, refuse an outside caller, check that the admin pages are served over plain HTTP to a private network and render, with the one-time setup code, from inside the read-only container, check that it starts with no provider set up, and clean up. — tests: manual

## Behaviour and edge cases

- Secrets (database password and the secrets key `MAILGATE_SECRETS_KEY`) go in `.env` as environment variables. Providers, their keys and the From address are not
  configuration: they are set up in the admin interface and stored encrypted in the database (provider-setup.md). `config/mailgate.json` is optional and mounted read-only;
  its `Sites` are only a one-time seed for an empty database (sites.md SIT-009). See `deploy/mailgate.example.json`.
- The database must exist and the login in the connection string must be allowed to create tables in it: mailgate applies its migrations at start-up
  (`Mailgate:ApplyMigrations`, on by default). Run exactly one mailgate container.
- Changing the config file or `.env` needs `docker compose up -d` (it recreates the container).
- The port is published on loopback by default. To reach it from the LAN (sites and the admin interface), set `MAILGATE_BIND` to the Docker host's LAN address.
  Behind Nginx Proxy Manager, also set `TRUSTED_PROXIES` to the address mailgate sees the proxy at (the refusal log line names it); without a proxy leave it empty. See deploy/README.md.
- The database is not backed up by mailgate; back up the SQL Server database as the owner already does for other apps.

## Security and privacy notes

The container has no writable filesystem except `/tmp`, runs unprivileged and holds secrets only in memory. The image never contains `.env` or the config file
(`.dockerignore`). `/healthz` reveals nothing beyond up or down.

## Configuration

`Mailgate:ConfigFile` (default `/config/mailgate.json`). Compose settings are listed in `.env.example`.

## Verification

`HealthTests` and `ConfigurationFileTests` run the application in memory. OPS-004 to OPS-007 are checked by `deploy/smoke-test.sh`, which builds the
real image and runs it with a real SQL Server container.

## Known limitations

- Nothing is deployed by this repository; deployment steps are in deploy/README.md and are carried out by the owner (or with the owner's go-ahead).
- No metrics endpoint; logs go to the container's output.
- One instance only.

## Change log

- 2026-12-04: Initial spec and implementation (OPS-001 to OPS-007).
- 2026-12-05: Noted that sites in the config file only seed the database (no requirement changed).
- 2026-12-05: OPS-007 now also checks the admin interface in the container (`ADMIN_ENABLED` in `.env` and compose).
- 2026-12-12: Providers left `.env` and the config file (provider-setup.md); `.env` gains `MAILGATE_SECRETS_KEY` (required), `TRUSTED_PROXIES` became optional, and `ADMIN_ENABLED` defaults to true. OPS-007 now checks the plain-HTTP rule for private networks and the start without providers.
