# Platform documentation

Reference documentation for the Corfedo platform: how to build and test it, how to configure it, and how it is put together.
Step-by-step deployment and administration guides are on [docs.corfedo.ai](https://docs.corfedo.ai).

## Contributors

- [Setup](development/setup.md): tools, package restore, `./dev/run` commands, the browser toolchain and image builds.
- [Tests](development/tests.md): the default backend suite, test projects, fixtures and the test runner.
- [Explicit checks](development/explicit-checks.md): engine, storage, smoke and browser checks and their inputs.
- [Contract snapshot](development/contract-snapshot.md): what a rolling update must keep compatible, and how it is checked.
- [Release compatibility](development/release-compatibility.md): declaring the releases a release runs beside, the rules for
  changes while one is declared, and the release steps.
- [Browser client](../src/Corfedo.Channel.Web/client/README.md): the React client's structure and conventions.
- Test fakes: [Slack](../tests/Corfedo.Testing/Slack/README.md) and [Teams](../tests/Corfedo.Testing/Teams/README.md).

## Operators

- [Configuration](operations/configuration.md): environment naming, PostgreSQL connections and grants, process limits, failed
  events and the platform image.
- [Public hosting](operations/configuration-hosting.md): `Hosting` settings, routing by host and path, proxy trust and health
  endpoints.
- [Identity](operations/configuration-identity.md): secrets, setup and recovery, database logins, the issuer and resource roles,
  OAuth settings and sign-in connections.
- [Identity commands](operations/commands-identity.md): installation secrets, service accounts, API keys and OAuth connections.
- [Workload identity](operations/configuration-workload.md): how platform processes authenticate and call each other.
- [Integrations](operations/configuration-integrations.md): AI provider egress, Slack, Teams, answer delivery and forge connections.
- [Engine](operations/configuration-engine.md): the engine listener, fleet timing, builds, shared storage and Gateway read limits.
- [Updates](operations/updates.md): stopped and rolling updates, what `migrate` reports, and going back to the previous release.
- [Serving](areas/indexing-and-fleet/serving.md): the `engine-node`, `serving-policy configure` and `serving-status` commands and
  what they report.

## Code readers and auditors

- [Architecture](ARCHITECTURE.md): roles, projects, areas, how areas talk, and the checks that enforce them.
- [Serving](areas/indexing-and-fleet/serving.md): node admission, readiness, placement, publication and serving status.
- [Audit catalogue](reference/audit-catalogue.md): audited actions, their subjects and recorded details.
- [Public API](../openapi/README.md): the public HTTP contract and its wire rules.
