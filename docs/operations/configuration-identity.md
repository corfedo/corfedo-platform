# Identity configuration

This page covers the secret inputs, database logins, the issuer and resource roles, OAuth settings and sign-in connections. The
service account and API key commands are in [identity commands](commands-identity.md), and how processes authenticate each other is
in [workload identity](configuration-workload.md).

## Secrets and setup

| Input | Read by | Meaning |
| --- | --- | --- |
| `Secrets:KeyDirectory` | Every profile except `api` and `mcp`, and host commands | An `active-key` identifier and binary 32-byte `<identifier>.key` files, mounted read-only and the same for every process. |
| `Access:Setup:SecretFile` | `web` | A random setup secret of at least 32 characters. Completing setup refuses it from then on. |

The first workspace is set up in the browser at `/setup` on the base host (the finder host, or the workspace host in
`SingleTenant`). `recovery issue --workspace SLUG`, with `ConnectionStrings:Migration` and the `Hosting:*` settings, prints a
single-use recovery URL valid for 30 minutes for a workspace of a set-up installation whose administrators cannot sign in. Its page
repairs sign-in connections and, separately, appoints an administrator. Serving credentials cannot issue recovery URLs or read
installation secrets, data-protection keys or browser tickets.

`installation-secrets generate` writes the key directory, the OAuth key sets and the setup secret of a new installation
([identity commands](commands-identity.md#installation-secrets)).

## Database logins

The `corfedo_authentication` login (`ConnectionStrings:Authentication`) holds the authentication grants. The processes that sign
browsers in (Web and the issuer) and those that authenticate engines (the Gateway and Control) receive it: the `web`, `issuer`,
`gateway`, `control`, `issuer-gateway`, `mcp-gateway`, `identity-and-resources` and `combined` profiles. The issuer connection holds
the authentication and OAuth issuer grant sets; resource roles that delegate to a Gateway hold the read-only OAuth validation set and
run without Corfedo Work. Combined roles need the union of the grants of their parts. In a split deployment the issuer uses
`corfedo_issuer` for both its connections and API and MCP use `corfedo_validation`. The SQL grant templates are shared with the
PostgreSQL test fixtures. Web registers PostgreSQL-backed ASP.NET Core key and ticket storage and generic confidential OIDC
code/PKCE middleware.

## Issuer and resource roles

Public clients authenticate through the `issuer` role, an OpenIddict authorization server. It needs PostgreSQL, the secret key
directory, upstream OIDC trust, its key file and a Gateway; it does not need engine connections, React assets, Web API routes, AI or
Worker. It serves `/oauth/*` (authorization, token and key set endpoints), its `/.well-known` metadata, the small authorization page
and bounded maintenance. It owns the sign-in callbacks (`/oauth/callback/*`) of every sign-in, including those Web starts: it creates
and admits the session, or records a test sign-in, through its own Gateway client on the Issuer channel, so Web needs the issuer at
its origin. The Issuer channel limits what the issuer's identity can invoke, but its database role can already write actors,
identities and sessions, so it does not contain a compromised issuer.

`api` and `mcp` are resource roles: they verify bearer credentials with the issuer's public keys and delegate to a Gateway, local or
remote, each with its own workload certificate. They never receive issuer private keys. `serve --profile NAME` selects one profile:
one per role, `combined` (every role), `issuer-gateway`, `mcp-gateway` and `identity-and-resources` (`issuer`, `gateway`, `api`,
`mcp` and `ai-api`). Run `serve --profile mcp-gateway` for MCP with a local Gateway, or
`serve --profile mcp` with the remote Gateway and workload settings. Every publisher requests the jobs of every subscription, so every role that runs a subscription, `integrations`
included, runs in every deployment, also without Slack; readiness lists the jobs of a missing role under `unservedJobs`.

The MCP role serves the 11 tool catalogue tools and `ask`, `ask_output` and `ask_cancel` through stateless Streamable HTTP at
`/mcp` on every workspace host, with protected-resource metadata at `/.well-known/oauth-protected-resource/mcp`. The SDK owns MCP
transport, discovery and the tool schemas of authenticated `tools/list`; OpenIddict validates credentials, and Corfedo checks
current admission on every request. There is no `/sse` endpoint, schema export directory or OpenAPI endpoint for MCP. Tools follow
the [public read wire rules](../../openapi/README.md), with structured results and JSON text blocks. A failed tool call returns an
error result with a safe public code, a fixed message (an invalid argument names the argument to correct), the request's
correlation ID and, for retryable codes, the seconds to wait before retrying. DCR is unsupported: clients use PKCE with exact localhost or private-use
redirects, or a Client ID Metadata Document when `Identity:OAuth:ClientMetadata:Enabled` is `true`. Consent approves the metadata and code category scopes a client requests. Tenant administrators
manage the workspace client policy and connections through the Gateway's browser-channel operations. The API role publishes the
issuer and resource anonymously at `GET /api/v1/authentication`. Corfedo's CLI and SDKs sign in as
`https://clients.corfedo.ai/cli.json` and `https://clients.corfedo.ai/sdk.json` with the redirect
`http://localhost/corfedo/callback`. Document redirects must be on a loopback host (`localhost`, `127.0.0.1` or `[::1]`); one listed
without a port accepts the same path on the client's dynamic port.

## OAuth settings

| Key | Roles | Meaning |
| --- | --- | --- |
| `Identity:OAuth:KeySetFile` | issuer | JWK Set with private signing (`use: sig`) and encryption (`use: enc`) keys; every replica reads the same file, and no role generates keys. |
| `Identity:OAuth:VerificationKeySetFile` | api, mcp | JWK Set with public signing keys only; private material is rejected. |
| `Identity:OAuth:AccessTokenLifetime` | issuer | Default 10 min, 10–60 min. |
| `Identity:OAuth:AuthorizationCodeLifetime`, `InteractionLifetime` | issuer | Defaults 5 and 10 min, at most 10 min and 1 h. |
| `Identity:OAuth:LockTimeout`, `CommitTimeout` | issuer | Defaults 10 s and 15 s, at most 1 min. |
| `Identity:OAuth:Human` | issuer | `MaxAuthenticationAge` (24 h), `ConnectionLifetime` (30 days), `InactivityExpiry` (7 days) and the bounds of tenant policy: `Minimum`/`MaximumAuthenticationAge`, `Minimum`/`MaximumLifetime`, `MaximumInactivity` |
| `Identity:ApiKeys` | issuer, commands | `PersonalKeysEnabledByDefault`, `PersonalDefaultLifetime`, `PersonalMaximumLifetime`, `MaximumActiveKeysPerActor` |
| `Identity:OAuth:Dpop` | resources | `ProofMaximumAge`, `ProofMaximumFutureSkew`, `ResourceReplayCacheEntries` |
| `Identity:OAuth:Assertions` | issuer | `MaximumJtiLength`, `MaximumLifetime`, `MaximumFutureIssue`, `MaximumPastIssue` |
| `Identity:OAuth:Maintenance` | issuer | `Interval`, `BatchSize`, `MaximumBatchesPerRun`, `RunBudget`, `RetentionMargin`, `LongestIssuedRefreshLifetime` |
| `Identity:OAuth:ClientMetadata` | issuer | `Enabled` (default off), `MaximumBytes`, `FetchTimeout`, `MinimumCacheLifetime`, `MaximumCacheLifetime`, `MaximumStaleness`, `FetchesPerHostPerMinute`, `NewClientsPerSourcePerHour`, `NewClientsPerHour`, `NewClientsPerInstallationPerHour`, `Retention`; development only: `AllowPrivateNetwork` |

The Host validates these before starting. Durations are invariant .NET time spans (`00:10:00`, `30.00:00:00`). Signing keys are RSA
of at least 2048 bits or P-256 (`alg`, if present, RS256 or ES256); encryption keys are private RSA of at least 2048 bits or symmetric
of at least 256 bits; every `kid` is unique. The first key of each purpose signs or encrypts new credentials; later keys stay for
verification and decryption until the credentials issued under them expire.

A key file, redacted:

```json
{ "keys": [
  { "kty": "RSA", "use": "sig", "kid": "signing-2026-10", "n": "<modulus>", "e": "AQAB", "d": "<redacted>", "p": "<redacted>", "q": "<redacted>", "dp": "<redacted>", "dq": "<redacted>", "qi": "<redacted>" },
  { "kty": "RSA", "use": "sig", "kid": "signing-2026-04", "n": "<modulus>", "e": "AQAB", "d": "<redacted>", "p": "<redacted>", "q": "<redacted>", "dp": "<redacted>", "dq": "<redacted>", "qi": "<redacted>" },
  { "kty": "RSA", "use": "enc", "kid": "encryption-2026-10", "n": "<modulus>", "e": "AQAB", "d": "<redacted>", "p": "<redacted>", "q": "<redacted>", "dp": "<redacted>", "dq": "<redacted>", "qi": "<redacted>" }
] }
```

Current tenant inactivity limits apply to existing connections from the last committed code or refresh redemption, or creation
before the first; the stored deadline also caps authority. Refresh records activity atomically with issuance. Maintenance finds
candidates first, then checks their current expiry or orphan status under the grant lock. Interaction and assertion replay share
PostgreSQL's expiry clock. Tenant selection can require an upstream provider, fresh authentication or configured acr/amr assurance;
its protected return state keeps the actor, tenant and original request, and a failed check ends the transition. Browser logout
revokes its session, not authorized client connections. OAuth roles hold `Microsoft.AspNetCore.Hosting.Diagnostics`, `OpenIddict`,
`Microsoft.AspNetCore.Authentication.OpenIdConnect` and `ModelContextProtocol` logs at Warning or above, so states, PKCE challenges,
codes, assertions and tokens do not reach logs. `SSL_CERT_FILE` in test and development Web environments trusts their CA for OIDC
backchannel HTTPS; production has no TLS-validation override.

## Sign-in connections

Workspace sign-in connections are stored per workspace and administered through `/web-api/settings/sign-in`. Web loads a
connection's OIDC configuration on demand and follows changes through the change feed. Each callback is
`https://{workspace host}/oauth/callback/{connection ID without hyphens}`, so a slug change changes it. `Identity:IssuerEgress:Mode` decides which issuers the Gateway accepts when a connection is saved and which ones Web calls for
discovery, keys and tokens. `Strict` (the default) allows HTTPS host names whose every resolved address is public.
`AllowPrivateNetwork` also allows loopback and private addresses, for self-hosted providers on an internal network and for the
development stack. Issuers are called over HTTPS only, with certificates validated against the process trust store in every mode.

`connections apply --configuration FILE` applies deployment-managed connections to a `SingleTenant` installation once setup has
created its workspace, with `ConnectionStrings:Migration` and `Secrets:KeyDirectory`. The file holds `connections`, at most 20
entries of `key` (stable; lowercase letters, digits, dots or hyphens), `name`, `issuer`, `clientId`, `clientSecretFile` (relative to
the file), optional `template` (`Generic`, `EntraId`, `Okta` or `GoogleWorkspace`), optional `mapping` (`Subject` or
`EntraObjectId`) and optional `preferred` (at most one). Applying is idempotent by key: a changed entry or secret replaces the working
revision, a changed issuer, client or mapping ends the connection's sessions and interactive client connections, and managed
connections no longer listed are disabled. Managed connections belong to the default workspace, stay in its allowed set, are
read-only in the Web UI and count towards its 20 connections. The issuer egress check does not apply to them.

## Procedures

- First workspace: supply the setup secret to Web, open `/setup`, enter the secret, name the workspace, configure its sign-in
  connection, run the test sign-in and confirm the tested identity as administrator; then remove the secret from the deployment.
- Secret key rotation: keep the old `<identifier>.key` files and change `active-key` to the new identifier before Web replicas
  restart.
- OAuth key rotation: add the new key first, roll the issuer, publish the new verification set to the resource roles, and remove the
  old key only after the credentials issued under it expire.
- After a slug change, update the redirect URI registered at each sign-in provider.
