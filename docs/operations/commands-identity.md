# Identity commands

This page is the reference of the host commands that generate installation secrets, create service accounts and manage API keys
and OAuth client connections: their input files, rules and output. Settings are in [identity configuration](configuration-identity.md).

```text
Corfedo.Host service-account create --configuration FILE
Corfedo.Host api-key create|set-keys|revoke|status --configuration FILE
Corfedo.Host oauth-connection revoke|status --configuration FILE
```

The commands use `ConnectionStrings:Migration` (the deployment credential), the `Identity:OAuth:*` and `Identity:ApiKeys:*`
settings and, for API keys (whose files name the workspace origin), the `Hosting:*` settings. They read a strict JSON file and print
identities, revisions and state, never credentials. Mutations of existing state require `ExpectedRevision` from `status`. The
commands that name a connection by ID and change it are bound to `TenantId`; a connection of another workspace is not found.

## Inputs

| Command | Input |
| --- | --- |
| `service-account create` | `TenantId`, `Name`, optional `Description`, `TenantRoles` (`RepositoryReader` and/or `RepositoryAdministrator`; `AccessManager` is rejected) and `RepositoryReaderIds` |
| `api-key create` | `TenantId`, `ActorId`, `Label`, `Capabilities`, `RepositorySelection`, optional `ExpiresAt`, exactly one of `PublicKeyFile` or `KeyFile`, and optional `Networks` (1–32 IP addresses or CIDR networks the key may be used from). The API base URI follows from the workspace origin and is printed |
| `api-key status`, `oauth-connection status` | `ClientConnectionId` |
| `api-key set-keys` | `TenantId`, `ClientConnectionId`, `ExpectedRevision`, `RetainKeyIds` and at most one of `PublicKeySetFile` or `KeyFile` for additions |
| `api-key revoke`, `oauth-connection revoke` | `TenantId`, `ClientConnectionId` and `ExpectedRevision` |

`service-account create` creates an active tenant-bound actor, a member membership and a profile, applies the requested grants and
records the system actor as creator.

## API keys

A public key file is one JWK with only `kty`, `crv`, `x` and `y`. Personal keys require an expiry within current policy.
Service-account keys may omit the expiry; a current policy maximum still caps their authority.

`RepositorySelection` is `{ "Mode": "All", "RepositoryIds": [] }` or `{ "Mode": "Only", "RepositoryIds": [123, 456] }`. `Only`
accepts up to 10,000 positive repository IDs and validates current product entitlements; an empty list grants no repository access.
Interactive consent offers the same All/Only choice with a paginated picker. The selection is fixed for the connection's lifetime;
refresh keeps it, and repository deletion removes its selection rows atomically. `All` is a ceiling for future access: every
operation checks current product access and delegated permissions.

`api-key status` returns the identity, current connection revision, framework validity and key IDs. `oauth-connection status`
returns the connection's ID, tenant, actor, kind, current revision (the `ExpectedRevision` of a revocation) and validity. `api-key set-keys` needs no file
when it only retains registered IDs. The resulting set must hold 1–2 distinct keys; unknown retained IDs and adding an already
registered key are rejected. Public sets contain new P-256 keys with the same four JWK members. Rotation replaces the public set
immediately for new assertions; issued access tokens keep their lifetime. `PublicKeySetFile` allows overlapping rotation.

`api-key revoke` revokes the connection's credentials and removes its endpoint and grant permissions. Public keys remain available to
`status`; a revoked key cannot be rotated or reactivated.

## Generated key files

For creation or rotation, `KeyFile` generates an ES256 P-256 key and writes a `corfedo_api_key` JSON file relative to the
configuration directory. The file holds the API URI, the client, connection, tenant and actor IDs, and the private JWK with its
RFC 7638 thumbprint as `kid`. The target must not exist; Unix permissions are 0600. Only public coordinates are registered. The file
is created before the change and written after it commits; failed mutations remove generated files and roll back database rows, and
existing files are preserved. When the file cannot be written after the commit, the command names the new key, which the operator
revokes. Output contains the path and public identities. The private key cannot be retrieved from the platform afterwards.

## Installation secrets

`installation-secrets generate --output DIR` writes the generated secrets of a new installation that are missing in `DIR` and keeps
every one that exists. It needs no configuration and no database, and no secret value reaches the output.

| File | Content |
| --- | --- |
| `keys/install-1.key`, `keys/active-key` | 32 random bytes, and the identifier naming them |
| `oauth/keys.json` | A P-256 signing key for ES256 (`signing-1`) and a 256-bit symmetric encryption key (`encryption-1`) |
| `oauth/verification.json` | The verification set, derived from an existing `oauth/keys.json` when missing (also for a rotated key set) |
| `setup-secret` | 48 hexadecimal characters |

A group is kept when `keys/active-key`, `oauth/keys.json` or `setup-secret` exists. Each file is written to a temporary file and
renamed into place without replacing one, with mode 0600 in directories it creates with mode 0700 (on Windows the files take the
permissions of their directory); access control lists inherited from the directory still apply.

`installation-secrets generate --kubernetes-secrets --configuration FILE` creates the same secrets as `Opaque` Kubernetes Secrets in
the pod's namespace with the pod's service account, which needs the `create` verb on Secrets. Only named Secrets that do not exist are
created; one that exists (409 Conflict) is neither read nor changed. Each name is optional:

```json
{ "KeysSecret": "corfedo-keys", "OAuthSecret": "corfedo-oauth", "SetupSecret": "corfedo-setup", "Labels": { "app.kubernetes.io/name": "corfedo" } }
```

`KeysSecret` holds `install-1.key` and `active-key`, `OAuthSecret` `keys.json` and `verification.json`, and `SetupSecret`
`setup-secret`; `Labels` label every created Secret.
