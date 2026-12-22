# SQL Deploy Studio

**Open-source database deployment and management for SQL Server, PostgreSQL and MySQL.**

[![Database engine integration](https://github.com/tironiluca/sql-deploy-studio/actions/workflows/multi-engine.yml/badge.svg?branch=main)](https://github.com/tironiluca/sql-deploy-studio/actions/workflows/multi-engine.yml)
[![Windows standalone smoke](https://github.com/tironiluca/sql-deploy-studio/actions/workflows/standalone-smoke.yml/badge.svg)](https://github.com/tironiluca/sql-deploy-studio/actions/workflows/standalone-smoke.yml)
[![MIT license](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

SQL Deploy Studio brings versioned SQL migrations, approval workflows, schema
and data comparison, a query workspace, and fleet-wide drift monitoring together
in one self-hosted web application. Use it to review database changes before they
run, promote a reviewed release across environments, investigate differences,
and keep an auditable deployment history.

**[Website](https://tironiluca.github.io/sql-deploy-studio/)** · **[Try interactive demo](https://tironiluca.github.io/sql-deploy-studio/demo/)** ·
[Get started](#quick-start) · [Database compatibility](docs/multi-engine.md) ·
[Documentation](docs/README.md) · [Examples](examples/getting-started/) ·
[Contribute](CONTRIBUTING.md)

![SQL Deploy Studio query workspace comparing results from sample development and testing databases](docs/screenshots/query-comparison.png)

*Actual application UI captured with synthetic browser-test data. See the [mobile layout](docs/screenshots/query-comparison-mobile.png).*

## What you can do

| Workflow | Features |
| --- | --- |
| Review and deploy | Versioned Up/Down SQL, immutable release plans, approvals, dry runs, scheduled execution, staged rollouts, recovery and live logs |
| Explore and query | Object explorer, native SQL editor, typed parameters, saved queries, key-based result comparison and reviewable update scripts |
| Compare schemas | Catalog snapshots, schema differences, migration drafts, scheduled Git export and drift reporting |
| Manage a database fleet | Migration status matrix, baseline comparison, sandbox verification and impact analysis |
| Prepare test data | Reference-data comparison, reviewed changes, disposable database clones, and supported masking and lifecycle controls |
| Work as a team | Personal/project workspaces, scoped credentials, role-based approval, automation API and notification integrations |

Read the [detailed feature reference](docs/features.md) for individual workflows.

## Supported databases

| Engine | Native SQL & queries | Deployments | Schema / fleet / data tools |
| --- | --- | --- | --- |
| SQL Server / Azure SQL | Yes | Yes | Yes |
| PostgreSQL | Yes | Yes | Native, supported objects and types |
| MySQL | Yes | Yes | Native, supported objects and types |

This is **not** a SQL dialect translator or a cross-engine database migration tool.
Keep a deployment or comparison on one engine. PostgreSQL supports transactional
migrations where compatible; MySQL DDL requires explicit External mode because
it can implicitly commit. See the [full compatibility matrix](docs/multi-engine.md)
for dry-run behavior, supported objects and clone limitations.

## Quick start

### Windows (local, easiest)

1. Check [Releases](https://github.com/tironiluca/sql-deploy-studio/releases) for a Windows x64 package. Choose a version that includes the features you need, or build the current source below.
2. Extract the complete ZIP and run `SqlDeploy.Api.exe`. The app opens in your browser on loopback; no IIS or Active Directory required.
3. Add a connection to a disposable SQL Server, PostgreSQL or MySQL database.
4. Follow the [first migration walkthrough](examples/getting-started/) using sample SQL for your engine.

To build from source, install the .NET 10 SDK, Node.js 22+ and PowerShell 7.4+:

```powershell
git clone https://github.com/tironiluca/sql-deploy-studio.git
cd sql-deploy-studio
pwsh -File .\scripts\publish-standalone.ps1
```

The archive is written to `artifacts/SqlDeployStudio-win-x64.zip`. See [standalone hosting](docs/standalone.md) for connection setup, data storage and updates.

### Shared hosting / Android

- **Linux or Windows with HTTPS and OpenID Connect:** follow [hosted browser setup](docs/android.md). Android users connect through Chrome; there is no APK.
- **Windows Server / corporate intranet:** follow the [IIS and Windows authentication guide](docs/iis-hosting.md).
- **Docker Compose for infrastructure development:** follow [deployment configuration](docs/deployment.md#local--dev-via-docker-compose). The existing Compose file uses Windows authentication; its Linux API container cannot resolve Windows group membership as configured. Use the hosted OpenID Connect instructions for an authenticated Linux installation.

Before an upgrade of an existing installation, read the [workspace migration and upgrade guide](docs/workspaces.md).
Use [security guidance](docs/security.md), least-privilege accounts and disposable
databases before working with production connections. Never expose the local
standalone session to the network.

## Learn and contribute

- [Documentation index](docs/README.md) — architecture, installation, security, operations, API and feature guides.
- [Getting started examples](examples/getting-started/) — reversible native SQL migrations for the three database engines.
- [CI integration examples](examples/ci/) — automate release and deployment requests.
- [Roadmap](docs/feature-roadmap.md) — planned and partially qualified capabilities.
- [Contribution guide](CONTRIBUTING.md) — development, tests, and good first contributions.
- [Getting help](SUPPORT.md) — where to ask a question, report a bug or share an idea.

Found a bug or have an idea? [Open an issue](https://github.com/tironiluca/sql-deploy-studio/issues/new/choose).
Report vulnerabilities privately as described in [SECURITY.md](SECURITY.md).
If this project helps you, consider starring it or sharing your use case.

## Technology

ASP.NET Core 10, SQLite metadata storage, React, TypeScript, Vite, Monaco Editor,
SignalR, Microsoft.Data.SqlClient, Npgsql and MySqlConnector. Continuous
integration includes live PostgreSQL and MySQL fixtures, API tests, web checks,
browser regressions, and Windows standalone smoke tests.

## License

[MIT](LICENSE). Contributions are welcome.
