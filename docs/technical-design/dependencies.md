# Server dependencies

The runtime uses ASP.NET Core and the .NET cryptography platform for hosting,
authentication, certificate requests, and certificate issuance. No custom
cryptographic primitive or request-signing protocol is introduced.

| Package | Caller and reason | License |
|---|---|---|
| Npgsql.EntityFrameworkCore.PostgreSQL 10.0.3 | PostgreSQL adapter for the coordination module. | PostgreSQL |
| Microsoft.EntityFrameworkCore and Relational 10.0.10 | Durable transactions, bounded projections and migration model; explicit runtime pins align the host and tests. | MIT |
| YamlDotNet 16.3.0 | Strict source manifest decoding behind source ingestion. | MIT |
| Microsoft.AspNetCore.OpenApi 10.0.10 | Separate authenticated Agent and Operator contract documents. | MIT |
| Microsoft.OpenApi 2.7.5 | Patched transitive OpenAPI dependency, explicitly pinned. | MIT |

EF Design is development-only migration tooling. xUnit, Microsoft.NET.Test.Sdk,
WebApplicationFactory, and PostgreSQL Testcontainers are test-only dependencies.
The Rust dependencies are described in [the clients README](../../clients/README.md).
Locks record the resolved transitive graphs. Review vulnerability results on
every dependency update.

The OpenAPI override addresses
[GHSA-v5pm-xwqc-g5wc](https://github.com/advisories/GHSA-v5pm-xwqc-g5wc).
Upstream compatibility information is available in the
[Npgsql 10 release notes](https://www.npgsql.org/efcore/release-notes/10.0.html).
CSR loading uses the platform's signature verification with default options,
as documented by
[CertificateRequest.LoadSigningRequestPem](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.certificaterequest.loadsigningrequestpem?view=net-10.0).

## Dashboard dependencies

The dashboard in `dashboard/` is a separate application. Its two runtime npm
dependencies, Vue and Vue Router (both MIT), are bundled into static files at
build time; the page loads nothing from a third party. Build and test tooling
(Vite, TypeScript, Vitest, Vue Test Utils, happy-dom, and `openapi-typescript`,
which generates the API types from the Operator OpenAPI document) never reaches
the image. `openapi-typescript` declares a TypeScript 5 peer range; an npm
`overrides` entry lets it use the dashboard's TypeScript.
All versions are exact in `dashboard/package.json` and recorded with integrity
hashes in `dashboard/package-lock.json`. CI runs `npm ci` and
`npm audit --omit=dev --audit-level=high` on every change.

`dashboard/Dockerfile` builds with the official `node` Alpine image and serves
with `nginxinc/nginx-unprivileged` (Alpine). Both base images are pinned by tag
and digest in the Dockerfile; update them together with a review of the upstream
release notes and rebuild. The final image contains nginx, the static files, the
project's nginx configuration and start-up script, and the license, with no Node
runtime.

## Node Agent dependencies

The Agent adds these direct dependencies to the Rust workspace. Versions below
are the resolved versions in `Cargo.lock`; manifests constrain their compatible
release lines. Their upstream crate metadata lists MIT or `MIT OR Apache-2.0`,
except aws-lc-rs (`ISC AND (Apache-2.0 OR ISC)`), rustls
(`Apache-2.0 OR ISC OR MIT`), and aws-lc-sys, the AWS-LC C library that
aws-lc-rs compiles into the binaries
(`ISC AND (Apache-2.0 OR ISC) AND Apache-2.0 AND MIT AND BSD-3-Clause AND (Apache-2.0 OR ISC OR MIT) AND (Apache-2.0 OR ISC OR MIT-0)`).
Release builds set `AWS_LC_SYS_USE_SYSTEM=0`, so aws-lc-sys always builds its
bundled AWS-LC rather than linking one found on the build host.

| Package | Purpose |
|---|---|
| rcgen 0.14.11, aws-lc-rs backend | Standard P-256 key and CSR generation without an OpenSSL executable. |
| aws-lc-rs 1.19.0 | Ed25519 verification of the Agent release manifest. |
| rustls 0.23.48, aws-lc-rs provider | TLS for the Agent and the CLI. reqwest 0.12 would fall back to rustls's deprecated ring provider, so each client installs aws-lc-rs before building its HTTP client. |
| time 0.3.55 | Parse certificate expiration and schedule renewal. |
| dirs 7.0.0 | Resolve the local user's home directory. |
| sha2 0.11.3 | Verify Bundle and observed Skill-tree digests. |
| unicode-normalization 0.1.25 | Reject noncanonical and colliding portable Bundle paths. |
| toml_edit 0.25.15 | Preserve unrelated Codex TOML while changing Fleet-owned provider fields. |
| jsonc-parser 0.34.2 | Preserve unrelated OpenCode JSONC and comments while changing Fleet-owned provider fields. |

`tempfile` is test-only. The Agent uses standard-library file locks and filesystem
operations. The RustSec audit on 2026-09-08 loaded 1,242 advisories and reported no
vulnerabilities across the 193 locked packages. The separate crates.io index
refresh emitted a local registry warning; the advisory database fetch succeeded.

The CLIProxyAPI integration is an independent implementation of public HTTP and
client configuration formats. Compatibility research consulted the
MIT-licensed EasyCLIProxyAPI and CLIProxyAPI projects at the revisions recorded
in [the provisioning research](../research/cliproxy-client-provisioning.md).
Fleet does not vendor their source, catalog templates, or model data, so this
release adds no copied third-party notice.
