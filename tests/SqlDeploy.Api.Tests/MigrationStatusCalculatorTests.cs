using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationStatusCalculatorTests
{
    private static Migration M(string version, string up = "SELECT 1;", string down = "SELECT 0;", byte hashByte = 1)
        => new(version, up, down, [hashByte], version + "_x.sql");

    private static AppliedMigrationRow Row(string version, byte hashByte = 1, string? by = "alice")
        => new(version, [hashByte], new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc), by);

    [Fact]
    public void ClassifiesAppliedPendingDriftedAndOrphaned()
    {
        var files = new[] { M("0001"), M("0002", hashByte: 2), M("0003") };
        var applied = new[] { Row("0001"), Row("0002", hashByte: 9), Row("0000") };

        var cells = MigrationStatusCalculator.Cells(files, applied);

        Assert.Equal(MigrationStates.Applied, cells["0001"].State);
        Assert.Equal("alice", cells["0001"].AppliedBy);
        Assert.Equal(MigrationStates.Drifted, cells["0002"].State);
        Assert.Equal(MigrationStates.Pending, cells["0003"].State);
        Assert.Null(cells["0003"].AppliedAt);
        Assert.Equal(MigrationStates.Orphaned, cells["0000"].State);
    }

    [Fact]
    public void ATargetWithNoHistoryHasEverythingPending()
    {
        var cells = MigrationStatusCalculator.Cells([M("0001"), M("0002")], []);
        Assert.All(cells.Values, c => Assert.Equal(MigrationStates.Pending, c.State));
    }

    [Fact]
    public void DuplicateFileVersionsShareOneCellAndAreFlaggedOnTheColumn()
    {
        var files = new[] { M("0001"), new Migration("0001", "SELECT 2;", "", [2], "0001_other.sql") };
        Assert.Single(MigrationStatusCalculator.Cells(files, []));
        var column = Assert.Single(MigrationStatusCalculator.Columns(files, []));
        Assert.True(column.Duplicate);
        Assert.Equal("0001_x.sql", column.File);
    }

    [Fact]
    public void ColumnsAreOrdinalOrderedAndIncludeOrphansOnce()
    {
        var files = new[] { M("0010"), M("0002") };
        var columns = MigrationStatusCalculator.Columns(files, ["0001", "0001", "0002"]);
        Assert.Equal(["0001", "0002", "0010"], columns.Select(c => c.Version));
        Assert.True(columns[0].MissingFile);
        Assert.False(columns[1].MissingFile);
        Assert.True(columns[1].HasDown);
    }

    [Fact]
    public void SummaryCountsEachState()
    {
        var target = new Target { Name = "QA", Tags = ["QA"] };
        var cells = MigrationStatusCalculator.Cells([M("0001"), M("0002"), M("0003", hashByte: 2)], [Row("0001"), Row("0003", hashByte: 7), Row("0009")]);
        var view = MigrationStatusCalculator.Summarize(target, true, null, cells);
        Assert.Equal((1, 1, 1, 1), (view.Applied, view.Pending, view.Drifted, view.Orphaned));
        Assert.Equal("QA", view.TargetName);
    }
}
