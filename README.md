<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/corfedo-logo-dark.svg">
    <img src="docs/images/corfedo-logo-light.svg" alt="Corfedo" width="280">
  </picture>
</p>

<h1 align="center">Corfedo Platform</h1>

<p align="center">
  <a href="https://github.com/corfedo/corfedo-platform/actions/workflows/ci.yml"><img src="https://github.com/corfedo/corfedo-platform/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-FSL--1.1--ALv2-blue.svg" alt="License: FSL-1.1-ALv2"></a>
  <a href="https://docs.corfedo.ai/"><img src="https://img.shields.io/badge/docs-docs.corfedo.ai-783B56.svg" alt="Documentation"></a>
</p>

<p align="center"><strong>Search and read code across every repository you index, and ask Corfedo AI about it from the browser, Slack, Teams or your coding agent.</strong></p>

[Corfedo](https://corfedo.ai) is a self-hosted code search and AI service. It indexes the repositories you choose
across your code hosts and answers searches and questions across them, for people and coding agents.
This repository holds the Corfedo platform: the web app, Corfedo AI, the public API, the MCP server and the Slack and
Teams apps.

<p align="center">
  <a href="https://demo.corfedo.ai"><img src="https://img.shields.io/badge/Try_it_on_the_live_demo-demo.corfedo.ai-783B56?style=for-the-badge" alt="Try it on the live demo: demo.corfedo.ai"></a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/platform-hero-dark.png">
  <img src="docs/images/platform-hero.png" alt="Corfedo AI answers where OkHttp decides whether to retry a failed request. The answer cites RetryAndFollowUpInterceptor.kt, and the cited lines are open beside it. Below, the Corfedo app answers how acme/payments retries a failed charge in a Slack thread.">
</picture>

Search the demo without an account. Sign in with GitHub to ask Corfedo AI.

## Search, read and ask about your code

- [Search all your indexed repositories at once](https://docs.corfedo.ai/use/search/). Describe the code, name it or
  match exact text and regular expressions. Filter by repository, language, path, symbol or the packages a repository
  uses with the [query syntax](https://docs.corfedo.ai/reference/search-syntax/).
- [Read code in the browser](https://docs.corfedo.ai/use/code/) and find where a name is declared and used, in one
  repository or everywhere. Share links to the exact lines you read.
- [Ask Corfedo AI](https://docs.corfedo.ai/use/ask/) about your code once an administrator adds an AI provider.
  Answers cite the files and lines they are based on, and you can ask follow-up questions.
- Ask in [Slack](https://docs.corfedo.ai/use/ask/slack/) or [Microsoft Teams](https://docs.corfedo.ai/use/ask/teams/).
  Answers use only code you can read, and everyone in the channel sees them. Ask in a direct message to keep an
  answer private.
- Use Corfedo from your coding agent, terminal or application through [MCP, the CLI and the SDKs](#connect).
- Run it yourself on [one Docker host](https://docs.corfedo.ai/operate/single-host/) or
  [Kubernetes](https://docs.corfedo.ai/operate/kubernetes/), with repositories from
  [GitHub, GitLab, Gitea, Forgejo, Bitbucket Cloud, Azure DevOps and Gerrit](https://docs.corfedo.ai/workspace/sources/).

<p align="center">
  <img src="docs/images/platform-demo.gif" alt="A search for retryOnConnectionFailure -file:test typed on the live demo, then the matching files from six repositories with the matches highlighted.">
</p>

## Install

```sh
curl -fsSL https://get.corfedo.ai | sh
```

It installs Corfedo on one Docker host. Check the
[requirements](https://docs.corfedo.ai/operate/single-host/#requirements) first. Open the address the installer prints
and enter the setup secret to create the workspace and set up sign-in, then add repositories.
[Set up Corfedo](https://docs.corfedo.ai/get-started/) walks through it, and [Install on Kubernetes](https://docs.corfedo.ai/operate/kubernetes/) covers the Helm chart. The installer and the
chart are in [corfedo-install](https://github.com/corfedo/corfedo-install).

## Connect

- [CLI](https://github.com/corfedo/corfedo-cli): search, read and ask from your terminal and scripts
  ([docs](https://docs.corfedo.ai/connect/cli/)).
- SDKs for [.NET](https://github.com/corfedo/corfedo-dotnet-sdk), [Python](https://github.com/corfedo/corfedo-python-sdk)
  and [TypeScript](https://github.com/corfedo/corfedo-typescript-sdk), with tools for AI frameworks
  ([docs](https://docs.corfedo.ai/connect/)).
- MCP: connect Claude Code, Cursor, VS Code, Codex or another
  [supported client](https://docs.corfedo.ai/connect/mcp/clients/) to `/mcp` at your Corfedo address.
- [HTTP API](https://docs.corfedo.ai/connect/api/) for search, reads and Corfedo AI.

Corfedo AI over MCP and the API stays off until an administrator allows it.

## Develop Corfedo Platform

This repository holds `Corfedo.Host`, one .NET 10 executable composed from [Corfedo Troupe](https://github.com/corfedo/corfedo-troupe)
roles: web, sign-in, public API, MCP, Corfedo AI, background work and the Slack and Teams endpoints. A deployment runs
every role in one process or splits them across processes by profile.

[Documentation index](docs/README.md) · [Architecture](docs/ARCHITECTURE.md) ·
[Development setup](docs/development/setup.md) · [Contributing](CONTRIBUTING.md)

## License

Corfedo is Fair Source software licensed under the Functional Source License,
Version 1.1, ALv2 Future License (FSL-1.1-ALv2). See [LICENSE](LICENSE) and
[NOTICE](NOTICE).

You may inspect, modify, redistribute and self-host the software for purposes
permitted by the license, including internal commercial use. Competing Use,
as defined in the license, is prohibited during the FSL period.

Each version becomes available under Apache-2.0 on the second anniversary of
the date it is made available. During that period, the software is Fair Source,
rather than OSI-approved Open Source. Contact the Corfedo maintainers for
commercial licensing questions.
