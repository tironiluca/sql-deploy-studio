# Contributing to SQL Deploy Studio

1. Fetch the repository's default branch and create a dedicated worktree and feature branch for each feature or fix.

   ```bash
   git fetch origin
   git worktree add -b codex/my-change ../sql-deploy-studio-my-change origin/main
   cd ../sql-deploy-studio-my-change
   ```

2. Implement the change and run the checks that cover it. Run the API tests from the repository root and the web checks from `web/` as applicable.

   ```bash
   dotnet test tests/SqlDeploy.Api.Tests/SqlDeploy.Api.Tests.csproj -c Release
   ```

   ```bash
   npm ci
   npm run typecheck
   npm test
   npm run build
   ```

3. Review the diff, commit the completed change, and push the feature branch.

   ```bash
   git push -u origin codex/my-change
   ```

4. Open a draft pull request against the repository's default branch. Explain what changed and list the checks you ran.
