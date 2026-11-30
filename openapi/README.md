# Public search API v1

`api-v1.json` describes the 10 code reads (scope `corfedo:repositories:code:read`), 4 dependency reads (`/dependencies`, `/packages/...`,
scope `corfedo:repositories:dependencies:read`), 5 security reads (`/security/...`, scope `corfedo:repositories:security:read`), the saved
context endpoints (`/contexts`, scopes `corfedo:tenant:contexts:read`, `corfedo:tenant:contexts:write` and
`corfedo:tenant:workspace-contexts:write`) and the AI endpoints (`/ai/...`, scope `corfedo:ai:invoke`) served by the API role. Generate it
from the repository root after building the Host:

```sh
dotnet src/Corfedo.Host/bin/Debug/net10.0/Corfedo.Host.dll describe-api --output openapi/api-v1.json
```

Generation uses the serving endpoint catalogue and reserved example issuer/resource
URLs; it needs no database, engine, issuer, Web/AI services or sibling checkout.
Deployments configure their actual issuer and API resource identities.

Requests use camelCase properties, string discriminators and enums, and canonical
decimal strings for all 64-bit integers. Enums accept known labels regardless of
case and serialize as camelCase. Unknown request properties, duplicate properties,
unknown variants, integer enum values and quoted 32-bit numbers are rejected.
Responses are open: later versions add properties, enum labels and union kinds,
so a reader skips properties it does not know and accepts unknown labels and
kinds, keeping their text. Only requests and tool arguments are closed.
Null is allowed only on nullable properties. An omitted/null repository selection
uses accessible repositories; an explicit empty selection selects none.

Clients treat tokens and continuations as opaque and use connection information
to inspect the presented and effective capabilities. Tenant selection comes from
the admitted credential. `offline_access` requests human refresh and grants no
repository permission. Code reads address a repository by canonical name (forge
host, `/`, current name, such as `github.com/owner/name`), its trailing segments
(`owner/name` or `name`) when exactly one readable repository has them, or an
HTTP(S) URL; search scope name selectors, saved context repositories and AI sources and references use the
same names. A code read also takes a
repository-relative path or directory, and an optional `revision`: a full commit
SHA or a unique prefix of at least 7 hexadecimal characters. Without `revision` a
read uses the serving build; with one it reads the serving or retained build of
that commit, and otherwise returns status `stale` with `currentRevision`. A build
is never substituted, and every resolved response carries the full SHA as
`revision`. An unknown or unauthorized repository is `repository_not_found` with
readable names containing the name's last segment as `candidates`; an ambiguous
name is `ambiguous_repository` listing the readable matches; either lists at most
10 names. Tree
and symbol continuations stay on the build they started on while it is retained,
then return `stale`. Byte ranges are half-open UTF-8 offsets; lines are one-based
inclusive `{start, end}` (an empty range has `end = start - 1`). File bytes are
base64. Live search pages can change with publication, and every hit carries its
`revision`. Refresh does not extend an existing cursor's deadline.

Search results retain partial status, coverage and truncation.
A partial response without a continuation does not establish complete coverage.
Errors carry a stable code, a message, a correlation ID and an optional retry
delay. The message is generic, except that `invalid_argument` from `/search`
says why the text was rejected and how to rewrite it. Bearer challenges remain on authentication failures. `Retry-After` applies
to capacity or temporary-unavailability failures, not usable partial results.
Requests have a 256 KiB body limit; application limits apply to each read.

`POST /search` returns a `CodeSearchPage`: the most relevant results first, a page
at a time.

Search text follows <https://sourcegraph.com/docs/code-search/queries>. Unquoted
words are ranked by the files that contain them; `"…"` is a phrase (JSON escapes)
and `/…/` a regular expression in RE2 syntax, and both match exactly. Uppercase
`AND`, `OR` and `NOT` combine terms, and parentheses group them; lowercase `and`
and `or` are operators only between phrases, patterns, filters and groups, and
lowercase `not` only before one. `-filter:` negates a filter. Filters: `content:`
(`c:`), `file:` (`f:`, path regex), `language:` (`lang:`, `l:`), `repo:` (`r:`,
case-insensitive regex over canonical names such as
`github.com/owner/name`), `case:yes|no` (default `no`),
`type:file|path|repo|symbol`, `patterntype:keyword|regexp`,
`select:repo|symbol|symbol.<kind>` (`select:symbol` is `type:symbol`, and
`select:symbol.<kind>` is `type:symbol kind:<kind>`), `archived:yes|no|only`,
`fork:yes|no|only`, `visibility:any|public|private`,
`count:N|all` (results per page, up to the largest page) and `timeout:` (a duration
up to 60s). Corfedo adds `sym:` (declared symbol name regex), `kind:`, `org:` (exact
namespace), `context:`, `depends_on:` and `affected_by:`. Unsupported Sourcegraph
filters (revisions, commits, diffs, predicates) are rejected by name. Scope filters apply to the whole query. Beside a top-level `or`, those at the
start or the end of text without parentheses apply to all of it, as in
Sourcegraph; elsewhere they cannot appear inside `or`. Positive scope filters narrow the typed scope; archived repositories and forks
are included unless filtered. Unquoted text that has only short or common words is not
searched; every page lists it in `unsearchedTexts`, and quoting it matches it exactly.

`file` results carry the repository, path and revision and optional
`contentMatch` with sorted UTF-8 ranges, source chunks with relative highlights
and independent range/chunk truncation flags. `path` matches pattern terms
against paths and returns files without `contentMatch`. `repository` matches
pattern terms against authorized repository names; `select:repo` instead returns
repositories containing file matches. Repository results carry authorized IDs
and names. `symbol` returns declarations through symbol lookup; its pages
continue like the other searches, and each carries `declarationTotals`, the
declarations of the whole scope in total, per repository and per language,
lower bounds unless `complete`.

The paired engine/platform deployment replaces classic contracts directly.
Search continuations bind the projection and substring semantics; clients and
saved history must use these contracts. Release qualification includes wire,
HTTP and actual engine/gateway behavior checks.

Dependency and security reads name repositories as code reads do, resolved among
the repositories the read's permission covers, so a security reader's repository
resolves for security reads but not for code reads. A credential without the
read's scope gets `missing_scope` with the scope in `scope`. Dependency rows carry
`securityState` and `security` only with security read. Finding IDs are unique
within their repository. Reads with a tool form (all but `getPackageUsage` and
`listPackageFindings`) answer the record text the read tools return when the
request's `Accept` prefers `text/plain` to `application/json`; JSON stays the
default. `listDependencies` and `getSecurityFinding` send the repository's coverage
state (the body's `state` or `coverageState`) in `X-Corfedo-Coverage` in either
format. Advisory sources name their database and SPDX licence for attribution.

AI message and tool-result requests return `AiRunResult` as JSON or, with
`stream: true`, server-sent events. A streaming response's `text/event-stream`
media type names the event union in `x-corfedo-events` (`AiRunEvent`, a `oneOf`
discriminated by `type`, which is also the SSE event name). Journal-derived events
carry their sequence as `sequence` and SSE `id`; heartbeats are comment lines at
least every 15 seconds. A message's `sources` select repositories by ID, name or
glob and saved contexts by ID or name; each `references` item names one repository
by name or ID. Each must match a readable repository; IDs are stored on the run.
Enum labels are camelCase, 64-bit integers are strings, and an ended run has the
status `ended`. The API reads and deletes only conversations it started and reads,
reattaches to and cancels only their runs; a Web or Slack conversation or its run is
`not_found`.

The public JSON description is licensed under Apache-2.0; see LICENSE and NOTICE.
The implementation, application/internal/engine contracts and tests retain the
repository's FSL-1.1-ALv2 license. No public package or SDK is distributed here.
