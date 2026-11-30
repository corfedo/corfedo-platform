# Workload identity

This page covers how platform processes call each other: the workload certificate every such process holds, the internal listener,
remote addresses and what each calling role may assert. The engine listener is in [engine configuration](configuration-engine.md).

## Settings

| Key | Meaning |
| --- | --- |
| `Workload:TrustDomain` | The SPIFFE trust domain. |
| `Workload:Certificate`, `Workload:Key` | The process's X.509-SVID and key; the certificate file may carry intermediates after the certificate. |
| `Workload:CertificateAuthorities` | PEM bundle of trusted CAs. |
| `Workload:Addresses:<owner>` | Where remote calls to a role go: `https://host:port/`, `dns:///host:port` (balanced over TLS) or `http://host:port/`. |
| `Workload:CallerAuthentication` | What the internal listener requires: `Certificate` (default), a TLS client certificate to which the token is bound, or `Token`, the token alone, for a load balancer that terminates or re-encrypts TLS. |
| `Workload:TransportProtectedExternally` | `true` states that a mesh or the network protects the hop; required for an `http://` address or listener. |
| `Kestrel:Endpoints:internal` | The internal listener of a process that hosts `gateway`, `ai-api` or `ai-scripts`. |

Every process with an internal listener or a remote destination has one workload identity: an X.509-SVID with exactly one URI name
`spiffe://<Workload:TrustDomain>/profile/<profile>` naming the profile it serves, `CA:FALSE`, the `digitalSignature` key usage and,
when extended key usage is present, both TLS server and client authentication. Composition fails when the identity breaks these
rules, names another trust domain or profile, or is not issued under the bundle.

Both file sets are read every 60 seconds and reload independently without a restart. After startup, a failed reload or an identity
outside the bundle makes the process unready (`workload`) and logs `workload_identity_reload`. A renewed certificate or a changed
bundle takes effect within 60 seconds: callers move new calls and running streams to the new identity, and receivers end streams
whose caller is no longer trusted.

## Calls

In process, a sending role calls through a Host-bound local caller. Remote calls carry a workload token in `corfedo-workload`: a JWS
signed with the workload key, with the certificate chain in `x5c`, the caller role and the destination owner, valid for five minutes.
A `dns:///` address balances calls round-robin over every address of the name, verifies each server's certificate against that name,
and looks the name up again every 30 seconds and when a connection breaks, so with a Kubernetes headless Service calls reach added
pods and leave removed ones. An `http://` listener needs `Token`. The internal listener answers only operation routes, and operation
routes answer only on it; public traffic uses `Kestrel:Endpoints:public`.

## Caller roles

The roles a caller may call as are the sending roles of its profile, from the profile declarations in code. The `corfedo-schema`
value covers those declarations, so a change to a profile's roles is an authorization change, and processes that call each other run
the same release. The role decides what its calls may assert, by the same caller policy as that role's calls in process:

| Role | Asserts |
| --- | --- |
| `web` | Direct Browser |
| `api` | Direct Api |
| `mcp` | Direct Mcp |
| `issuer` | Direct Issuer |
| `integrations` | Direct Integration |
| `ai-executor`, `ai-scripts` | RunBound Ai |
| Other roles, `webhooks` and `scim` included | No invocations |

Host supplies immutable operation manifests from channel exposure lists, and the channels are part of the internal schema hash.
The Issuer channel exposes only sign-in completion (`access.membership.admit`, `access.sign_in.test.record`,
`access.setup.test.record`); the issuer asserts it with the flow that started the sign-in, Browser or Issuer, as the origin. The
Integration channel exposes `ai.runs.start` and `ai.runs.cancel`. The Api channel exposes the public AI operations, and the Mcp
channel the AI operations of `ask`, `ask_output` and `ask_cancel`.

A role without a local owner needs that owner's address and its own workload identity: `issuer` without a local `gateway` needs
`Workload:Addresses:gateway`, and `integrations`, `api` or `mcp` without a local `ai-api` need `Workload:Addresses:ai-api`.

A RunBound authority is resolved from the stored run and its started tool invocation; the asserted actor, permissions and selection
are replaced. Local and remote dispatch enforce the same manifest, permission and validity boundaries.
