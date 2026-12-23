# Public website and interactive demo

- [Product website](https://tironiluca.github.io/sql-deploy-studio/)
- [Interactive demo](https://tironiluca.github.io/sql-deploy-studio/demo/)

The demo is the real web application: the same React code, built from
`web/src/`. Its API calls are answered by a small sample backend inside the page
instead of a server, so interface changes reach the demo with the next
publication of the website. It is not a hosted instance of the product, and it
cannot connect to a database.

## What you can try

The workspace menu switches between SQL Server, PostgreSQL and MySQL. Each
workspace has four synthetic inventory databases: Development, Testing,
Production and Scratch.

- **Query** runs SQL on one or more databases, and Compare mode shows the
  differences between their rows. The saved query library has examples.
- **Schema Compare** finds a view and a column that Testing lacks. Save the
  difference as a migration and open it in Deploy.
- **Deploy**, **Approvals** and **History** take a migration through a dry run,
  an approval, its execution log and a rollback. One request is already waiting
  for approval.
- **Fleet** shows which migrations each database has and how it drifted from the
  stored snapshot, and checks a Down script on Scratch.
- **Schema Snapshots** stores another baseline.

Pages without sample data, such as connections, backups, Git releases and
settings, are left out of the menu. An action that the sample backend does not
support says so.

## Limits

- The sample databases run `SELECT` with joins and groups, simple `INSERT`,
  `UPDATE` and `DELETE`, and changes to tables, columns and views. Other SQL is
  refused with a message. The engine imitates each dialect closely enough for
  the samples; do not use it to judge compatibility or performance.
- Checks, plans, approvals and records follow the server's rules in simplified
  form. The API and its database engines remain the reference.
- Everything is in memory. Reloading the page or selecting **Reset demo**
  restores the sample data.

No account, connection string, analytics or external service is involved. The
page's content security policy refuses every connection that a script tries to
open, and only scripts from the site itself run. The SQL editor needs inline
styles and a worker, which the policy allows for this page. GitHub Pages serves
the static files.

## How it works

| File in `web/website/demo/` | Purpose |
|---|---|
| `main.ts` | Trims the menu, installs the sample backend and starts the application |
| `backend/server.ts` | The API endpoints that the demo answers |
| `backend/sandbox.ts`, `sampleData.ts` | One workspace and its synthetic data |
| `backend/deployments.ts`, `migrations.ts` | Plans, approvals, execution and migration checks |
| `backend/schema.ts` | Schema comparison, update scripts and drift |
| `backend/database.ts`, `sqlParser.ts` | The in-memory SQL engine |
| `backend/logHub.ts` | Live log events for the SignalR client |

The product contains no demo code. When an API response changes, update the
sample backend too: the type check covers most responses through the types in
`web/src/api.ts`, a unit test compares the demo's endpoints with the controller
routes, and the browser tests walk through the pages. To add a page, answer its
API calls in `server.ts` and add it to the list in `main.ts`. Use synthetic data
only.

## Develop and test the website

With Node.js 22+:

```bash
cd web
npm ci
npm run typecheck
npm run test:pages:unit
npm run build:pages
npx playwright install chromium
npm run test:pages
```

The build produces `web/pages-dist/`, separate from the production web build
(`web/dist/`). Browser tests serve the static files at the same project subpath
used by GitHub Pages; they check links, layout, the sample workflows and
the network policy. To use a Chromium that is already installed, set
`PAGES_CHROMIUM_PATH` to its executable. To inspect the built site locally, run
`node website/tests/serve-pages.mjs` from `web/`, then visit
`http://127.0.0.1:5182/sql-deploy-studio/`.

## GitHub Pages publishing

In repository Settings → Pages, select **GitHub Actions** as the source.
The [website workflow](../.github/workflows/pages.yml) builds and tests relevant
pull requests, but deploys only a successful build from `main`. It uploads only
the public static output, not the application backend or its configuration.
The workflow is independent of downloadable Windows releases.

After deployment, the repository's About website link can point to
`https://tironiluca.github.io/sql-deploy-studio/`.

For real database testing, use the self-hosted application and
[disposable database walkthrough](../examples/getting-started/).
