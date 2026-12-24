# Contributing to SQL Deploy Studio

Thank you for helping improve SQL Deploy Studio. Contributions to documentation,
examples, tests, accessibility, and database engine support are all welcome.

## Find a change

- Read the [feature roadmap](docs/feature-roadmap.md) and
  [database compatibility matrix](docs/multi-engine.md).
- Search [open issues](https://github.com/tironiluca/sql-deploy-studio/issues)
  for bugs or planned work; check related pull requests before starting.
- Great first contributions include a reproducible engine-specific test,
  a clarification to installation instructions, a small accessibility fix,
  or an example that uses a disposable database.
- For a larger design change, open an issue first and describe the use case,
  expected behavior, and relevant engine limitations.

## Set up a development branch

Install the .NET 10 SDK, Node.js 22+ and Git. Fork the repository if you do not
have push access, clone your fork, and add the upstream repository if needed:

```bash
git clone https://github.com/YOUR-USERNAME/sql-deploy-studio.git
cd sql-deploy-studio
git remote add upstream https://github.com/tironiluca/sql-deploy-studio.git
git fetch upstream main
git worktree add -b feature/my-change ../sql-deploy-studio-my-change upstream/main
cd ../sql-deploy-studio-my-change
```

If you are working directly in the upstream repository, use `origin/main`
instead. Use a dedicated worktree and feature branch for each feature or fix,
and keep each completed change in its own descriptive commit.

Name the branch `type/short-description` for what it does, such as
`fix/42-login-timeout`. The type is `feature`, `fix`, `docs`, `ci`, `chore`,
`refactor`, `test`, `perf` or `security`. The *Branch name* check refuses
anything else in this repository. Choose the name before you open the pull
request, because renaming its branch closes it.

## Run the checks

From the repository root:

```bash
dotnet test tests/SqlDeploy.Api.Tests/SqlDeploy.Api.Tests.csproj -c Release
```

The optional live native integration tests use
`SQLDEPLOY_TEST_POSTGRES_CONNECTION` and `SQLDEPLOY_TEST_MYSQL_CONNECTION`
with the [supported connection options](docs/api-reference.md#post-apitargets).
Use disposable databases; tests may create and delete objects and databases.
These native-engine tests may return early when their variable is unset. The
integration workflow provides PostgreSQL and MySQL service fixtures. SQL Server
integration cases report an explicit skip without `SQLDEPLOY_TEST_SQL_CONNECTION`.
The [P1 qualification runbook](docs/qualification/p1.md) documents the fail-closed
LocalDB CI tier, external disposable-target tests and intended-host acceptance.

From the repository root, build and test the web app:

```bash
cd web
npm ci
npm run typecheck
npm test
npm run build
npx playwright install chromium
npx playwright test
cd ..
```

On Linux, Playwright may need system libraries (`npx playwright install --with-deps chromium`).
Browser tests mock API responses, so there is no need to connect production
databases. Use synthetic data in any new examples, fixtures and screenshots.

Windows packaging and LocalDB smoke testing are documented in
[standalone hosting](docs/standalone.md). Shared-host authentication requirements
are documented in [security notes](docs/security.md).

## Submit your contribution

1. Review the diff and add or update targeted tests and documentation.
2. Commit each completed change and push your feature branch to your fork (or
   to the upstream repository if you have write access).

   ```bash
   git push -u origin feature/my-change
   ```

3. Open a draft pull request against `main`. Explain the problem, your changes,
   engine/hosting coverage, risks, and the checks you ran. Link the issue if one
   exists and include redacted screenshots for UI changes.
4. Address review feedback and mark the PR ready when the checks pass.

Database changes should preserve approval, credential, workspace, and
reconciliation boundaries. Do not treat generated migration or rollback SQL
as safe without review and testing. Never include connection secrets, tokens,
private SQL, or real customer data in a contribution.

Please follow the [community guidelines](CODE_OF_CONDUCT.md). Report
vulnerabilities using [SECURITY.md](SECURITY.md), not a public issue.
