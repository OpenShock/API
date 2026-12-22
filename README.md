# OpenShock API

[![Documentation](https://img.shields.io/badge/docs-mkdocs-blue.svg)](https://openshock.org)
[![GitHub license](https://img.shields.io/github/license/openshock/frontend.svg)](https://raw.githubusercontent.com/openshock/frontend/master/LICENSE)
[![GitHub Sponsors](https://img.shields.io/badge/GitHub-Sponsors-ff69b4)](https://github.com/sponsors/openshock)
[![Discord](https://img.shields.io/discord/1078124408775901204)](https://discord.gg/openshock)

<table>
  <tr>
    <td>master</td>
    <td><a href="https://github.com/OpenShock/API/actions/workflows/ci-build.yml"><img src="https://github.com/OpenShock/API/actions/workflows/ci-build.yml/badge.svg?branch=master" alt="Build Status" /></a></td>
    <td><a href="https://github.com/OpenShock/API/actions/workflows/codeql.yml"><img src="https://github.com/OpenShock/API/actions/workflows/codeql.yml/badge.svg?branch=master" alt="CodeQL Status" /></a></td>
  </tr>
  <tr>
    <td>develop</td>
    <td><a href="https://github.com/OpenShock/API/actions/workflows/ci-build.yml"><img src="https://github.com/OpenShock/API/actions/workflows/ci-build.yml/badge.svg?branch=develop" alt="Build Status" /></a></td>
    <td><a href="https://github.com/OpenShock/API/actions/workflows/codeql.yml"><img src="https://github.com/OpenShock/API/actions/workflows/codeql.yml/badge.svg?branch=develop" alt="CodeQL Status" /></a></td>
  </tr>
</table>

### API Documentation

You can access our Open API Doc here:

https://api.openshock.app/scalar/viewer

The API is described by two OpenAPI documents, both listed in the viewer:

| Document | URL | Contents |
|----------|-----|----------|
| SDK (default) | `/openapi.json` | The third-party subset: endpoints taking an API token or hub token, plus public anonymous ones (backend info, public shares, public profiles and stats, device pairing) |
| Frontend | `/openapi/frontend.json` | The complete API: everything in the SDK document plus what only the OpenShock frontend uses (session-only account, session and token management, signup, login, password reset, OAuth, admin) |

Build third-party clients from `/openapi.json`.

# Configuration

The API can be configured using the following environment variables.
These variables should be available to all containers in the stack.
Preferred way is a .env file.

| Variable                                  | Required | Default value | Allowed / Example value                                                                                  |
|-------------------------------------------|----------|---------------|----------------------------------------------------------------------------------------------------------|
| `OPENSHOCK__DB__CONN`                     | x        |               | `Host=postgres-server-host;Port=5432;Database=openshock;Username=openshock;Password=superSecurePassword` |
| `OPENSHOCK__DB__READCONN`                 |          | `DB__CONN`    | Connection for lag-tolerant reads, may point at replicas. Always opened read-only                        |
| `OPENSHOCK__DB__MIGRATIONCONN`            |          | `DB__CONN`    | Session-level connection to the primary for migrations, never through a transaction-mode pooler          |
| `OPENSHOCK__DB__SKIPMIGRATION`            |          | `false`       | `true`, `false`                                                                                          |
| `OPENSHOCK__DB__DEBUG`                    |          | `false`       | `true`, `false`                                                                                          |
| `OPENSHOCK__ACCOUNT__REGISTRATIONENABLED` |          | `true`        | `true`, `false` - `false` disables new user sign-ups                                                     |
| `OPENSHOCK__FRONTEND__BASEURL`            | x        |               | `https://my-openshock-instance.net` or `https://shocklink.net`                                           |
| `OPENSHOCK__FRONTEND__SHORTURL`           | x        |               | `https://myoi.net` or `https://shockl.ink`                                                               |
| `OPENSHOCK__FRONTEND__COOKIEDOMAIN`       | x        |               | `my-openshock-instance.net`                                                                              |
| `OPENSHOCK__REDIS__CONN`                  | x        |               | `redis-server-host:6379`                                                                                 |
| `OPENSHOCK__MAIL__SENDER__EMAIL`          | x        |               | `system@my-openshock-instance.net`                                                                       |
| `OPENSHOCK__MAIL__SENDER__NAME`           | x        |               | `MyOpenShockInstance System`                                                                             |
| `OPENSHOCK__MAIL__TYPE`                   | x        |               | `MAILJET`, `SMTP`, `AMAZONSES`, `NONE`                                                                  |
| `OPENSHOCK__TURNSTILE__ENABLE`            | x        |               | `true`, `false`                                                                                          | |

Refer to the [Npgsql Connection String](https://www.npgsql.org/doc/connection-string-parameters.html) documentation page
for details about `OPENSHOCK__DB_CONN`.

Behind a transaction-mode PgBouncer, add `No Reset On Close=true` to `CONN` and `READCONN`: Npgsql's reset is a
`DISCARD ALL` round trip on every close, and there is no session of ours to reset anyway. Keep `Maximum Pool Size` per pod
modest, so that all pods together stay within the pooler's `max_client_conn`. Point `MIGRATIONCONN` straight at the
primary. The read connections (`READCONN`, or `CONN` when it is unset) are opened with
`Options=-c default_transaction_read_only=on`, which PgBouncer accepts from 1.26 on, and from 1.20 on with
`track_extra_parameters = default_transaction_read_only`. An older or unconfigured PgBouncer refuses them.

Refer to [StackExchange.Redis Configuration](https://stackexchange.github.io/StackExchange.Redis/Configuration.html)
documentation page for details about `OPENSHOCK__REDIS__CONN`.

## OpenID Connect

Self-hosted instances can enable one OpenID Connect provider for sign-up, login and account linking.
Register a confidential web client with the provider. Enable the authorization code flow with PKCE
(S256), allow the `openid`, `profile` and `email` scopes, and register the exact redirect URI
`https://api.example.org/oauth/oidc/callback` using your public API hostname.

Set all three variables on the API and restart it. Leave the section unset to disable the provider.

| Variable | Value |
| --- | --- |
| `OPENSHOCK__OAUTH2__OIDC__AUTHORITY` | Exact HTTPS issuer from discovery, including any path or trailing slash, e.g. `https://id.example.org/realms/openshock` |
| `OPENSHOCK__OAUTH2__OIDC__CLIENTID` | Client ID |
| `OPENSHOCK__OAUTH2__OIDC__CLIENTSECRET` | Client secret |

The API advertises `oidc` in `GET /1`. Accounts are identified by issuer and subject (`sub`).
Changing the issuer or the subject mapping breaks existing links. Users with an existing account should
sign in first and link the provider in Settings → Connections. Matching email addresses never link accounts
automatically. Only a provider-confirmed address (`email_verified: true`) counts as verified.

## Turnstile

When Turnstile enable is set to `true`, the following environment variable is required:

| Variable                          | Required | Default value | Allowed / Example value |
|-----------------------------------|----------|---------------|-------------------------|
| `OPENSHOCK__TURNSTILE__SITEKEY`   | x        |               |                         |
| `OPENSHOCK__TURNSTILE__SECRETKEY` | x        |               |                         |

## Avatars

Optional. Without it nobody can upload an avatar. With it, users can upload an image, which is stored in a bucket of
any S3-compatible service ([Cloudflare R2](https://developers.cloudflare.com/r2/), MinIO, Amazon S3, ...) and loaded by
browsers straight from `PUBLICBASEURL`.

A user without an avatar is shown their [Gravatar](https://gravatar.com/), or the OpenShock icon if they turned
Gravatar off in their account. Set `GRAVATARENABLED` to `false` to show nobody's Gravatar, whatever they chose.

| Variable                                  | Required | Default value | Allowed / Example value                          |
|-------------------------------------------|----------|---------------|--------------------------------------------------|
| `OPENSHOCK__AVATARS__PUBLICBASEURL`       | x        |               | `https://cdn.my-openshock-instance.net`          |
| `OPENSHOCK__AVATARS__KEYPREFIX`           |          | `avatars/`    | Empty, or a path ending in `/` (see below)       |
| `OPENSHOCK__AVATARS__S3__SERVICEURL`      | x        |               | `https://ACCOUNT_ID.r2.cloudflarestorage.com`    |
| `OPENSHOCK__AVATARS__S3__BUCKET`          | x        |               | `openshock`                                      |
| `OPENSHOCK__AVATARS__S3__ACCESSKEYID`     | x        |               |                                                  |
| `OPENSHOCK__AVATARS__S3__SECRETACCESSKEY` | x        |               |                                                  |
| `OPENSHOCK__AVATARS__S3__REGION`          |          | `auto`        | `auto` (R2), `us-east-1` (MinIO)                 |
| `OPENSHOCK__AVATARS__S3__FORCEPATHSTYLE`  |          | `false`       | `true` for MinIO                                 |
| `OPENSHOCK__AVATARS__PROCESSORPATH`       |          | Next to the API | Path of the avatar processor executable        |
| `OPENSHOCK__AVATARS__GRAVATARENABLED`     |          | `true`        | `true`, `false`                                  |
| `OPENSHOCK__AVATARS__ALLOWMASSORPHANDELETION` |      | `false`       | `true`, `false` (Cron only, see below)           |

The variables marked as required are only required to take uploads. `GRAVATARENABLED` can be set on its own.

- With the provided `docker-compose.yml`, put these in the `.env` file under the names above. The compose file hands
  them to the API, the gateway and Cron as they are, and leaves out the ones that are not set.
- `KEYPREFIX` is put in front of every object key, so the bucket can hold other things as well. It must not start with
  a `/`, can only contain letters, digits, `-`, `_`, `.` and `/`, and no part between two `/` can be `.` or `..`:
  `avatars/` and `openshock/avatars/` work, `/avatars/` does not.

- An avatar's URL is `PUBLICBASEURL` followed by its object key (`avatars/<user id>/<avatar id>`, no file extension), so
  `PUBLICBASEURL` must serve the bucket's objects publicly: a custom domain or CDN in front of the bucket. The API only
  ever writes and deletes objects. Cron also lists the bucket, for its weekly cleanup, so its access key needs that
  too (`s3:ListBucket` on Amazon S3). An avatar is a WebP, animated if the upload was,
  and the object's `Content-Type` is what says so, so whatever serves the bucket must pass that on.
- The **API** needs all of these. The **gateway** only links to avatars and needs `PUBLICBASEURL` and `GRAVATARENABLED`
  (and `KEYPREFIX`, if changed); without `PUBLICBASEURL` it does not link to the avatars users have. **Cron** deletes the avatars of the
  accounts it deletes, and once a week deletes whatever in the bucket no user points at anymore. It needs the same
  variables as the API, apart from `PROCESSORPATH`.
- The weekly cleanup deletes nothing when more than half of the avatars in the bucket (of 20 or more) belong to no
  user, as that usually means Cron is pointed at the wrong bucket or database. It says so in its log. If deletions
  failed for a while and the backlog is real, check that `S3__BUCKET` and the database are the right ones, set
  `ALLOWMASSORPHANDELETION` to `true` on Cron, let the cleanup run once, and remove it again.
- Uploads are decoded and re-encoded by a separate program, the avatar processor ([AvatarProcessor/](AvatarProcessor)),
  so that this does not happen inside the API. The container image includes it. When building from source it is built
  together with the API if `cargo` is installed. On Linux it limits its own memory and processor time and can open no
  files or sockets, but it runs as the same user as the API.

## EMail

### MAILJET

You need these environment variables to use [Mailjet](https://www.mailjet.com/):

| Variable                           | Required | Default value | Allowed / Example value |
|------------------------------------|----------|---------------|-------------------------|
| `OPENSHOCK__MAIL__MAILJET__KEY`    | x        |               |                         |
| `OPENSHOCK__MAIL__MAILJET__SECRET` | x        |               |                         |

### Amazon SES

You need these environment variables to use [Amazon SES](https://aws.amazon.com/ses/) (sent through the SES v2 API).
The sender address or its domain must be a verified SES identity. Leave both keys empty to use the default AWS
credential chain (`AWS_*` environment variables, shared profile, IAM role).

| Variable                                       | Required | Default value | Allowed / Example value |
|------------------------------------------------|----------|---------------|-------------------------|
| `OPENSHOCK__MAIL__AMAZONSES__REGION`           | x        |               | `eu-central-1`          |
| `OPENSHOCK__MAIL__AMAZONSES__ACCESSKEYID`      |          |               | `AKIA...`               |
| `OPENSHOCK__MAIL__AMAZONSES__SECRETACCESSKEY`  |          |               |                         |
| `OPENSHOCK__MAIL__AMAZONSES__CONFIGURATIONSET` |          |               | `openshock-transactional` |

### SMTP

You need these environment variables to use SMTP:

| Variable                                   | Required | Default value | Allowed / Example value            |
|--------------------------------------------|----------|---------------|------------------------------------|
| `OPENSHOCK__MAIL__SMTP__HOST`              | x        |               | `mail.my-openshock-instance.net`   |
| `OPENSHOCK__MAIL__SMTP__PORT`              |          | `587`         | `587`                              |
| `OPENSHOCK__MAIL__SMTP__USERNAME`          | x        |               | `system@my-openshock-instance.net` |
| `OPENSHOCK__MAIL__SMTP__PASSWORD`          | x        |               | `superSecurePassword`              |
| `OPENSHOCK__MAIL__SMTP__SECURITY`          |          | `Auto`        | see below                          |
| `OPENSHOCK__MAIL__SMTP__VERIFYCERTIFICATE` |          | `true`        | `true` or `false`                  |

`SECURITY` controls how the connection is encrypted:

- `Auto`: implicit TLS on port 465, required STARTTLS on any other port (e.g. 587)
- `SslOnConnect`: implicit TLS
- `StartTls`: required STARTTLS, fails if the server does not offer it
- `StartTlsWhenAvailable`: STARTTLS if offered, otherwise plaintext
- `None`: no encryption (local test servers only)

The older `OPENSHOCK__MAIL__SMTP__ENABLESSL` is still honoured when `SECURITY` is unset: `true` behaves like `Auto`,
`false` like `StartTlsWhenAvailable`.

## security.txt

The API, gateway and cron containers can publish a [`security.txt`](https://securitytxt.org/) file (RFC 9116) at
`/.well-known/security.txt`, telling security researchers where to report a vulnerability in **your** instance.
It is disabled until a contact is configured. Do not put OpenShock's contact details here for an instance OpenShock
does not operate.

| Variable                                    | Required | Default value | Allowed / Example value                                                      |
|---------------------------------------------|----------|---------------|------------------------------------------------------------------------------|
| `OPENSHOCK__SECURITYTXT__CONTACT`           |          |               | Comma separated `mailto:` or `https:` URIs, e.g. `mailto:security@my-openshock-instance.net` |
| `OPENSHOCK__SECURITYTXT__EXPIRES`           | x (if contact is set) |  | `2027-10-31T00:00:00Z` - should be less than a year ahead                    |
| `OPENSHOCK__SECURITYTXT__POLICY`            |          |               | `https://my-openshock-instance.net/security-policy`                          |
| `OPENSHOCK__SECURITYTXT__ACKNOWLEDGMENTS`   |          |               | `https://my-openshock-instance.net/security-thanks`                          |
| `OPENSHOCK__SECURITYTXT__PREFERREDLANGUAGES`|          |               | `en, de`                                                                     |

Once the `Expires` date has passed the file is no longer served (and a warning is logged at startup), so renew the
date before it runs out. A `security.txt` only covers the exact host it is served from, and only from the root of
that host: when the API is mounted under a path prefix, serve the file from whatever answers at the root instead
(usually the frontend).

## (Live Control) Gateway
These are the environment variables for the live control gateway.
They are only required on the gateway container and are configuration local to the gateway.

| Variable                      | Required | Default value | Allowed / Example value                                             |
|-------------------------------|----------|---------------|---------------------------------------------------------------------|
| `OPENSHOCK__LCG__FQDN`        | x        |               | `de1-gateway.my-openshock-instance.net` `de1-gateway.shocklink.net` |
| `OPENSHOCK__LCG__COUNTRYCODE` | x        |               | `DE` or `XX` as a placeholder / unknown                             |


# Deployment / Self Hosting

The OpenShock stack consists of the following components:

- Postgres 18+ as database, with the [TimescaleDB](https://github.com/timescale/timescaledb) extension in its
  Community edition (the Apache-2 only `-oss` builds lack features the schema needs). It has to be in
  `shared_preload_libraries`, the API refuses to start otherwise. The `db` service in `docker-compose.yml` uses such an
  image built on top of `postgres:18` (`ghcr.io/openshock/postgres-timescaledb`), so an existing `postgres:18` data directory can
  be reused as is.
- Redis-Stack (with keyspace events KEA) (preferably [DragonflyDB](https://github.com/dragonflydb/dragonfly))
- One or multiple APIs (container, API)
- One or multiple gateways (container, LCG)
- One or multiple cron daemons (container, CRON)
- [Frontend](https://github.com/OpenShock/Frontend) - stateless, can run on edge

## Requirements

OpenShock instance needs to be under the same domain name to work correctly. This is due to cookie limitations in
browsers.

Frontend: `https://openshock.app`
API: `https://api.openshock.app`
LCG: `https://de1-gateway.openshock.app`

In this case your cookie domain would be `openshock.app`, even if the frontend would be hosted under e.g. `https://frontend.openshock.app`

## Using Docker (provided docker-compose.yml)

1. Grab the `docker-compose.yml` and `.env` file from the repository
2. Change the values in the `.env` file
3. Adjust traefik to your needs (e.g. add SSL certificates)

Run with `docker compose up -d`

---

You could also bring your own reverse proxy.  
You would need to remove traefik from the `docker-compose.yml` and route the traffic in your reverse proxy.

## Upgrading to TimescaleDB

Control logs are stored in a TimescaleDB hypertable. When upgrading an existing instance:

**With the provided `docker-compose.yml`:** pull the new compose file and run `docker compose up -d`. The `db` service
now uses `ghcr.io/openshock/postgres-timescaledb`, which is `postgres:18` with TimescaleDB on top, so your existing
`postgres-data` directory is reused and the API migrates it on startup.

**With your own Postgres:** before upgrading OpenShock

1. Install the TimescaleDB Community edition for your Postgres version (e.g. the `timescaledb-2-postgresql-18` package
   from Timescale's repository). The `-oss` builds and managed offerings that only ship the Apache-2 edition do not
   work.
2. Add `timescaledb` to `shared_preload_libraries` in `postgresql.conf` and restart Postgres.
3. Make sure the database user OpenShock connects with may run `CREATE EXTENSION timescaledb` (usually a superuser),
   or create the extension in the OpenShock database yourself.

The API checks this on startup and refuses to migrate otherwise. Existing control logs are converted in place, from
then on they are kept for a year by a retention policy.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Everyone taking part in the project is expected to follow our
[Code of Conduct](CODE_OF_CONDUCT.md).

## Security

Found a security vulnerability? **Please do not open a public issue.** Report it privately as described in the [security policy](SECURITY.md).

## Sponsor

You can support the OpenShock dev team here: [Sponsor OpenShock](https://github.com/sponsors/OpenShock)
