using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationRollbackPlanTests
{
    private static Migration M(string file, string down = "SELECT 0;")
        => new(MigrationParser.VersionOf(file), "SELECT 1;", down, [], file);

    [Fact]
    public void RollsBackExactlyTheAppliedVersionsNewestFirst()
    {
        var all = new[] { M("0001_a.sql"), M("0002_b.sql"), M("0003_c.sql"), M("0004_d.sql") };

        var plan = MigrationRunner.PlanRollback(all, ["0002", "0003"]);

        Assert.Equal(["0003", "0002"], plan.Select(m => m.Version));
    }

    // The incident this guards: the target's previous head was "test.sql" and
    // the deployment applied "dbo.NFN". Rolling back "to the old head" found
    // nothing to undo because "dbo.NFN" sorts before "test.sql", yet the target
    // was reported as rolled back.
    [Fact]
    public void VersionsThatSortBeforeAnOlderHeadAreStillRolledBack()
    {
        var all = new[] { M("test.sql"), M("dbo.NFN_SOC_TEMPLATE_PARAMS_BY_RESINS.sql") };

        var plan = MigrationRunner.PlanRollback(all, ["dbo.NFN"]);

        Assert.Equal(["dbo.NFN"], plan.Select(m => m.Version));
    }

    [Fact]
    public void LeavesOtherMigrationsAloneEvenWhenTheyAreNewerThanTheApplied()
    {
        var all = new[] { M("0001_a.sql"), M("0002_b.sql"), M("0003_never_applied_here.sql") };

        var plan = MigrationRunner.PlanRollback(all, ["0001"]);

        Assert.Equal(["0001"], plan.Select(m => m.Version));
    }

    [Fact]
    public void NothingAppliedMeansNothingToRollBack()
        => Assert.Empty(MigrationRunner.PlanRollback([M("0001_a.sql")], []));

    [Fact]
    public void AMigrationWithoutADownScriptFailsTheWholePlanBeforeAnythingRuns()
    {
        var all = new[] { M("0001_a.sql"), M("dbo.NFN_x.sql", down: "") };

        var ex = Assert.Throws<InvalidOperationException>(() => MigrationRunner.PlanRollback(all, ["0001", "dbo.NFN"]));

        Assert.Contains("dbo.NFN", ex.Message);
        Assert.Contains("no Down script", ex.Message);
        Assert.Contains("Nothing was rolled back", ex.Message);
        Assert.Contains("still applied: 0001, dbo.NFN", ex.Message);
    }

    [Fact]
    public void ReportsEveryProblemMigrationNotJustTheFirst()
    {
        var all = new[] { M("0001_a.sql", down: ""), M("0002_b.sql", down: " ") };

        var ex = Assert.Throws<InvalidOperationException>(() => MigrationRunner.PlanRollback(all, ["0001", "0002"]));

        Assert.Contains("0001", ex.Message);
        Assert.Contains("0002", ex.Message);
    }

    [Fact]
    public void AnAppliedVersionWhoseScriptIsGoneFailsThePlan()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MigrationRunner.PlanRollback([M("0001_a.sql")], ["0009"]));

        Assert.Contains("0009", ex.Message);
        Assert.Contains("no longer exists", ex.Message);
    }

    [Fact]
    public void ALoadedPlainSqlUploadHasNoDownScriptAndSoCannotBePlanned()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rollback-plan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "dbo.NFN_SOC_TEMPLATE_PARAMS_BY_RESINS.sql"), "CREATE OR ALTER FUNCTION dbo.NFN() RETURNS int AS BEGIN RETURN 1 END");

            var loaded = new MigrationParser().Load(dir);

            Assert.Throws<InvalidOperationException>(() => MigrationRunner.PlanRollback(loaded, ["dbo.NFN"]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
