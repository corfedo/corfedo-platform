# Public hosting

This page covers how public requests reach the platform: the `Hosting` settings, how the `Host` header selects a workspace, which
role serves which path, proxy trust, health endpoints and request correlation.

## Settings

Every role that accepts public requests (`web`, `issuer`, `api`, `mcp`, `webhooks`, `scim`), the Gateway and `integrations` read
`Hosting`:

| Key | Meaning |
| --- | --- |
| `Hosting:Mode` | `SingleTenant` or `MultiTenant`; must match the installation's mode, which setup stores when it creates the first workspace. |
| `Hosting:PublicOrigin` | `SingleTenant` only: the HTTPS origin of the default workspace. |
| `Hosting:BaseDomain`, `Hosting:Port` | `MultiTenant` only: workspaces are `https://{slug}.{BaseDomain}[:Port]`; the port is omitted for 443. The base domain itself is not a workspace origin, but it can be the finder origin. |
| `Hosting:FinderOrigin` | `MultiTenant` only: the workspace finder, the base domain or one reserved label below it (for example `https://app.corfedo.app`). |
| `Hosting:ReservedSlugs:N` | Names under the base domain with their own DNS records, in addition to the built-in reserved names. |
| `Hosting:TrustedProxies:N` | At most 32 IP addresses or CIDR networks of reverse proxies allowed to assert `X-Forwarded-For` and `X-Forwarded-Proto`; empty by default. |
| `Hosting:ProxyHops` | Trusted proxy hops in front of the platform (1–5, default 1), such as a load balancer followed by an ingress controller. |

## Routing

The `Host` header selects the workspace; any host that is not a workspace, an alias or the finder receives 404. Forwarded host
headers are never read, so proxies must preserve the original `Host`. Only configured proxies may assert the client address and
scheme; unconfigured loopback peers are not trusted. In `MultiTenant`, startup fails when an existing slug or alias is reserved or
the finder label is not.

Each workspace origin is its OAuth issuer, with its API resource at `/api` and MCP resource at `/mcp`. The issuer is served on every
workspace origin (same scheme, host and port), never on a separate authentication host: Web starts sign-ins with correlation
cookies on the workspace origin, and the issuer completes them there and sets the host-only `__Host-corfedo` session cookie that Web
reads, so a browser never sends one workspace's cookies to another. One `issuer` service may serve all workspaces. When roles run as
separate processes, ingress routes these paths on each workspace host:

| Path | Role |
| --- | --- |
| `/oauth/*`, `/.well-known/oauth-authorization-server`, `/.well-known/openid-configuration` | `issuer` |
| `/api/*` | `api` |
| `/mcp`, `/.well-known/oauth-protected-resource/*` | `mcp` |
| `/scim/v2/{directory ID}/` (workspace and alias hosts) | `scim`, which shares the public listener in `combined` |
| Everything else | `web` |

Public traffic reaches Kestrel (`Kestrel:Endpoints:public`) over plain HTTP from a trusted reverse proxy that terminates TLS.
Requests to the issuer's protocol endpoints, `/.well-known`, `/api`, `/mcp` and `/scim` whose effective scheme is not HTTPS, or
whose host is not a workspace or alias host, are rejected rather than redirected.

## Health endpoints and correlation

`/health/live` and `/health/ready` answer requests that reach a process directly: orchestrator probes, the image's health check and
a load balancer's health checker. A request that a trusted proxy forwarded (a connection from an address in `Hosting:TrustedProxies`
that carries `Forwarded`, `X-Real-IP` or any `X-Forwarded-*` header) receives an empty 404 on every path under `/health` and for
every method. Forwarding headers from any other address do not change the answer, and a role without `Hosting` settings answers
every request.

Public ingress gives every request one server-generated correlation, returned as `X-Correlation-ID`, and one request origin: the
correlation, the user-agent text truncated to 512 characters and the connection address as resolved by the trusted-proxy rules.
Every invocation and audit entry of the request copies them; audit entries persist them, and read events carry them without
persisting them. The Web client shows the correlation as a support reference on failures.

## Procedures

- A `MultiTenant` deployment needs a wildcard DNS record and certificate for `*.{BaseDomain}`. An explicit DNS record under the
  base domain overrides the wildcard, so every such name (`www`, `status`, a mail host, …) must be reserved, built in or in
  `Hosting:ReservedSlugs`. `SingleTenant` needs one name and certificate.
- Restrict `/scim/` by address at the reverse proxy, or run the `scim` role in its own process.
- Reverse proxies overwrite client-supplied `X-Forwarded-For` and `X-Forwarded-Proto`.
- Forwarded headers do not encrypt the proxy-to-Kestrel hop: restrict that network path and the backend listener. Health endpoints
  keep answering on their listener addresses.
