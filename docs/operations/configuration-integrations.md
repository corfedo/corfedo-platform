# Integration configuration

This page covers the settings of outbound and inbound integrations: AI provider egress, Slack, Teams and forge connections, with
the roles that read each key.

## AI provider egress

`Ai:ProviderEgress` is the deployment's rule for provider calls of the AI API, checked when a connection is saved, and of the AI
Executor, checked again on every connection against the resolved addresses. Certificates are always validated and provider calls
never use a proxy.

| Key | Meaning |
| --- | --- |
| `Ai:ProviderEgress:Mode` | `Strict` (default): HTTPS to host names whose every address is public. `AllowPrivateNetwork`: HTTPS to any address. `Insecure`: HTTP or HTTPS to any address. |
| `Ai:ProviderEgress:Endpoints:<Kind>` | Replaces a provider's fixed endpoint with a mock or a gateway (below). |
| `Ai:ProviderEgress:IdentityEndpoints:Entra` | Replaces `https://login.microsoftonline.com` as the base of Entra ID token requests (`/{tenant}/oauth2/v2.0/token`). |
| `Ai:ProviderEgress:IdentityEndpoints:Google` | Replaces `https://oauth2.googleapis.com` as the base of Google token requests (`/token`). |

| Kind | What the override replaces and serves |
| --- | --- |
| `Anthropic`, `OpenAi`, `DeepSeek`, `OpenRouter` | The fixed endpoint |
| `Bedrock` | Both Region endpoints (runtime and control plane): `/anthropic`, `/openai/v1`, `/foundation-models`, `/inference-profiles` |
| `Foundry` | Both resource hosts: `/anthropic`, `/openai/v1` |
| `Gemini` | The fixed endpoint: `/v1beta` |
| `Vertex` | The location host: `/v1/projects/{project}/locations/{location}/...` |

Overrides obey the mode: a mock provider on a private address needs `AllowPrivateNetwork`, or `Insecure` when it serves plain HTTP.

## Slack

`webhooks` serves the request URLs `/webhooks/slack/{app ID}` (also on alias hosts and the finder host, since Slack keeps a
configured URL), verifies each request with the app's signing secret and records it. `integrations`, which runs in every deployment,
processes the records and starts runs over the AI API. Tenant administrators create tenant apps in the product, with their
credentials in tenant secret envelopes and the signing secret in a verification envelope, the only envelope table the `webhooks`
login reads. Deployment apps, offered to every workspace, come from configuration, each role holding only its share:

| Key | Read by | Meaning |
| --- | --- | --- |
| `Integrations:Slack:Apps:N:SlackAppId` | Gateway, `webhooks`, `integrations` | Slack's app ID (`A…`); at most 10 deployment apps. |
| `Integrations:Slack:Apps:N:ClientId`, `:Name` | Gateway, `webhooks`, `integrations` | The OAuth client ID, and the name shown to administrators (at most 35 characters, default `Corfedo`). |
| `Integrations:Slack:Apps:N:ClientSecretFile` | Gateway | File with the OAuth client secret, for the install and Sign in with Slack code exchanges. |
| `Integrations:Slack:Apps:N:SigningSecretFile` | `webhooks` | File with the signing secret. |

The Gateway keeps the deployment apps' records in step at startup; an app removed from configuration is disabled. A deployment
app's request URL, install callback `/integrations/slack/install/callback` and link callback `/link/callback` are on the finder
origin (`MultiTenant`) or the public origin. In `MultiTenant` the Web role's finder host forwards these callbacks to the workspace
that started the install or link. Transient processing failures are retried after 2 s, 10 s, 30 s and 2 min; other failures, and the
last retry's, end the request with the failure recorded on the inbound record, which delivery health shows.

Both roles need `Secrets:KeyDirectory`. `webhooks` connects as the login named in `Database:Grants:Webhooks`, and `integrations`
without a local `ai-api` needs `Workload:Addresses:ai-api` and its workload identity ([workload identity](configuration-workload.md)).

Tenant apps with Socket Mode need no `webhooks`: `integrations` holds their connections on leased slots and moves a draft app to
ready once its app-level token opens a connection.

| Key | Default | Meaning |
| --- | --- | --- |
| `Integrations:Slack:SocketMode:Slots` | 2 (at most 10) | Connections per app across all `integrations` replicas |
| `Integrations:Slack:SocketMode:Lease`, `:Renew` | `00:00:30`, `00:00:10` | The slot lease and its renewal |
| `Integrations:Slack:SocketMode:Reconnect`, `:MaximumReconnect` | `00:00:01`, `00:05:00` | Reconnect backoff |

## Teams

`webhooks` serves the messaging endpoints `/webhooks/teams/{app ID}`, verifies the Bot Connector's token against the Bot Framework
signing keys (`login.botframework.com`) and the app's Entra application ID, and records each activity. It also serves the forwarded
admin consent link `/webhooks/teams/consent/{request ID}` and its callback `/webhooks/teams/consent/callback`, which record the
consenting tenant without a Corfedo session. The Gateway requests app tokens from Entra (`login.microsoftonline.com`) to check saved
credentials and a consenting tenant. Tenant apps keep their credential (client secret or certificate) in a tenant secret envelope;
`webhooks` holds no Teams credential. Deployment apps are multi-organisation Entra applications in the operator's tenant:

| Key | Read by | Meaning |
| --- | --- | --- |
| `Integrations:Teams:Apps:N:ApplicationId`, `:TenantId` | Gateway, `webhooks`, `integrations` | The Entra application (client) ID and its home tenant; at most 10 deployment apps. |
| `Integrations:Teams:Apps:N:Name` | Gateway, `webhooks`, `integrations` | The name shown in Teams and to administrators (at most 30 characters, default `Corfedo`). |
| `Integrations:Teams:Apps:N:ClientSecretFile` | Gateway, `integrations` | File with the client secret. |
| `Integrations:Teams:Apps:N:CertificateFile`, `:CertificatePasswordFile` | Gateway, `integrations` | Instead of a secret: the certificate with its private key (PEM, or PKCS#12 with the file holding its password). |

A deployment app's messaging endpoint and forwarded consent callback are on the finder origin (`MultiTenant`) or the public origin.
Its consent callback `/integrations/teams/consent/callback` and link callback `/link/callback` are on the finder origin in
`MultiTenant`, which forwards them to the workspace that started them.

## Answer delivery

`integrations` delivers the answers of every provider on one delivery lease source:

| Key | Default | Meaning |
| --- | --- | --- |
| `Integrations:Relay:Lease`, `:Progress`, `:Poll` | `00:00:30`, `00:00:10`, `00:00:01` | The delivery lease, how often a delivery commits its progress, and polling |
| `Integrations:Relay:MaximumDeliveries` | 32 | Deliveries per process |
| `Integrations:Relay:FailureBackoff`, `:MaximumFailureBackoff` | `00:00:10`, `00:10:00` | Retry backoff of a failed delivery, doubled per failure up to the maximum |
| `Integrations:Relay:MaximumFailures` | 6 | Failed attempts a delivery may have |
| `Integrations:Slack:Relay:Append`, `:Status`, `:Update` | `00:00:01`, `00:00:03`, `00:00:03` | Slack stream append, status and message update intervals |
| `Integrations:Slack:Relay:StreamSwitch`, `:StreamSwitchCharacters` | `00:08:00`, 11000 | After either, a stream switches to a progress message |
| `Integrations:Slack:Relay:MessageCharacters`, `:StatusRefresh` | 12000, `00:30:00` | Message size and status refresh |
| `Integrations:Teams:Relay:Interval`, `:StreamRepeat`, `:Update` | `00:00:01`, `00:00:10`, `00:00:03` | Teams request interval (at least 10 ms), stream repeat and message update |
| `Integrations:Teams:Relay:StreamSwitch`, `:MessageBytes` | `00:08:00`, 80 KiB | Stream switch time (Teams streams last 10 min) and message size (at most 90 KiB) |

## Forge connections

The Gateway operations `catalog.forge_connections.save`, `get`, `list`, `test` and `delete` manage a workspace's forge connections,
`save_sync` sets a connection's synchronization schedule, and `request_sync` requests discovery or a change check, which the Worker
runs. Reads need the tenant's Sources read permission and changes Sources write. `save` checks a supplied credential with the forge
before storing it, and `test` checks the stored one and records the outcome as the connection's health. Credentials are encrypted in
tenant secret envelopes; responses and audit contain no key or token material. Clone access carries a credential unless the clone is anonymous.

Provider, origin and credential kind are separate and fixed for a connection. Credential kinds are GitHub App, and access tokens of
GitHub, GitLab, Gitea (also Forgejo), Bitbucket Cloud, Azure DevOps and Gerrit. The origin is `https://host[:port]` with a DNS host name and
no path, user information, query or fragment; IP literals and `localhost` are rejected, and names resolving to private addresses are
accepted.

| Provider | Origin | API base |
| --- | --- | --- |
| GitHub | `https://github.com` (default) or a GitHub Enterprise Server origin | `https://api.github.com/` or `<origin>/api/v3/` |
| GitLab | `https://gitlab.com` (default) or a self-managed origin | `<origin>/api/v4/` |
| Gitea, Forgejo | Required | `<origin>/api/v1/` |
| Bitbucket Cloud | `https://bitbucket.org` only | `https://api.bitbucket.org/2.0/` |
| Azure DevOps | `https://dev.azure.com` only | `https://dev.azure.com/` |
| Gerrit | Required, served at the host root | `<origin>/a/` |

Forge calls use HTTPS with the system trust store and do not follow redirects. Discovery uses opaque provider cursors and supports
nested namespace selectors. Build requests capture immutable settings and exact commits. The Worker reads forge credentials for pull
synchronization, so every profile except `api` and `mcp` needs `Secrets:KeyDirectory`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Sources:Forge:Sync:Providers:<Provider>:ChangeCheck`, `:Discovery` | `00:15:00`, `01:00:00`; Bitbucket Cloud `01:00:00`, `06:00:00` | The shortest scheduled intervals a connection can choose; each must be one of the selectable intervals (change checks 15, 60, 360 or 1440 minutes, discovery 60, 360 or 1440) |
| `Sources:Forge:Sync:Reserve` | 0.2 | Fraction of a provider rate limit that synchronization leaves unspent |
| `Sources:Forge:Sync:RepositoriesPerSlice`, `:PagesPerSlice`, `:SliceDuration` | 100, 5, `00:02:00` | Slice bounds (1–1000, 1–100, 10 s–10 min) |
| `Sources:Forge:Sync:FailureBackoff` | `00:05:00` | The wait after a provider failure that a later slice may resolve (network, invalid response) |

## Procedures

- Register a Slack deployment app's install and link callbacks in the Slack app.
- Register the three Teams redirect URLs (consent callback, link callback and forwarded consent callback) as Web redirect URLs of the
  Entra application.
- A forge whose certificate comes from a private CA needs that CA in the image's trust store.
