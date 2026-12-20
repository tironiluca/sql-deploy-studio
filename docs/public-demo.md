# Public website and interactive demo

- [Product website](https://tironiluca.github.io/sql-deploy-studio/)
- [Interactive demo](https://tironiluca.github.io/sql-deploy-studio/demo/)

The public demo is a guided, browser-only simulation with fictional inventory
rows and three synthetic environments. It is not a publicly hosted instance
of the deployment application.

Choose SQL Server, PostgreSQL, or MySQL, compare sample query results by ID,
inspect the proposed reorder-point column, and simulate a checked, approved
rollout through Development, Testing, and Production. The schema and fleet views
reflect the simulated rollout. The demo reuses the production query comparison
algorithm; the schema, approval and deployment workflows are illustrative.
MySQL migration examples declare external transaction handling because DDL can
implicitly commit. No live database or SQL parser is involved in the demo.

No account, connection string, external API, analytics, or database is required.
The production site's API client is not included in the demo runtime. Its
content security policy disallows network connections initiated by scripts and
does not allow external scripts. Progress exists in memory and is cleared by
reset, engine changes, or reload. The same-origin static assets are served by
GitHub Pages.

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
used by GitHub Pages; they check links, layout, sample workflow behavior and
the network policy. To inspect the built site locally, run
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
