# Corfedo browser

React 19, TanStack Router/Query and the browser-only Web API form one same-origin
application. Vite produces static files served by the Web role. Node is build
and development tooling; no Node server is deployed.

From the repository root, use `./dev/run npm ci`, `./dev/run npm run build` and
`./dev/run npm test`. `./dev/run npm run format` formats the sources with Prettier and
`./dev/run npm run format:check` checks them; `.prettierignore` lists the generated, shadcn and
brand files it leaves alone. `./dev/run npm run dev` starts the development server in front of a running platform; the
environment it needs is in [Development setup](../../../docs/development/setup.md). The generated Web API description lives in
openapi/web-api.json; `npm run generate` regenerates its fetch client. No public API
or protobuf client is imported by the browser.

Query keys include actor, session security context and tenant. Navigation switches
the protected Query client, aborts its lifetime and clears previous data. Every
asynchronous operation checks its starting context before admitting a result.
Logout clears the UI immediately and submits an antiforgery-protected server
revocation. Focus/visibility and bounded periodic checks refresh session authority;
a cross-tab notification requests a fresh check, never supplies authority.
Provider tokens are not persisted in browser storage.

Router validates member-page cursors/limits and coordinates the tenant overview
through Query. Its loaders return no server-state payload. Membership mutations
use current access revisions; conflicts reload affected queries.

A run in progress is followed through a same-origin Web API server-sent event stream
(`src/features/ai/runStream.ts`) under the SecurityScope lifetime: it reconnects from its
journal cursor after a dropped connection and from a snapshot after a gap. No executor
identity or token belongs in the browser.

TypeScript6.0.3 is pinned because Hey API0.99.0 cannot use TypeScript7.0.2's compiler
API. The pinned Node26.10.0 runtime is confined to .local/tools. Dependency notices
are emitted with the production assets; generated Hey API runtime notices are
included under public/licenses. Brand inputs and hashes are listed in
assets-manifest.json and remain reserved brand material.

## Design system

Tailwind CSS 4 and shadcn/ui (New York, Radix) over the brand tokens.
`src/styles/brand/corfedo-tokens.css` is the
only source of brand values; `src/styles/app.css` maps them to the semantic roles the components use
and defines status colours, which never reuse garnet or rose. Dark mode follows `data-corfedo-theme`
when the user chose a theme, otherwise the system setting, so first paint needs no script.

- `src/components/ui/` holds generated shadcn components owned by the platform and restyled to the
  brand tokens. `npx shadcn add` resolves `cn` from a package of that name and adds `next-themes`; point
  generated imports at `@/lib/utils` and theme access at `@/app/theme` instead.
- `src/components/corfedo/` holds product components: copy-ready snippets, the Connect channel list,
  the MCP client selector, numbered setup instructions, evidence chips, and the Not
  available yet state. `src/features/connect/` holds the Connect pages, the API key form revealed by
  "Create API key", browser key generation and the one-time key-file download.
- `/design` shows the component gallery. Conversations (the workspace landing) and unbuilt
  sections render fixture data until their Web API exists, in every build. Connect pages show the
  issuer, API and MCP URLs of the current workspace origin (`src/features/connect/installation.ts`).

## URL and state

URL state follows these rules:

- Every search parameter goes through the route's `validateSearch` (`src/routes/search.ts`).
  Unknown or malformed values become the default; only route identities show not found.
- A choice that changes the page's subject is a path segment (`/connect/cli`). A choice that
  changes the view of the same subject is a search parameter (`/connect?client=cursor`),
  falling back to the last local choice, then the first option. View changes and opening or
  closing a preview replace the history entry; submitting a query or filter pushes one.
- `preview` holds a reference token (`kind:id`), never a name, path or secret.
- Local preferences go through `src/app/preferences.ts` (`corfedo:` keys). A preference tied to
  an actor includes the actor ID. Nothing is written until the user makes a choice, so a default
  session leaves browser storage empty. Private keys and tokens are never stored.
