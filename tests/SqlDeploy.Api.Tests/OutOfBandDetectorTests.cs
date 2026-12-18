using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class OutOfBandDetectorTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 10, 15, 8, 0, 0, DateTimeKind.Utc);
    private readonly TestAppDb _app = new();

    [Fact]
    public void ADeploymentInsideTheWindowExplainsTheChange()
        => Assert.True(OutOfBandDetector.OverlapsDeployment([(T0.AddMinutes(10), T0.AddMinutes(12))], T0, T0.AddMinutes(30)));

    [Fact]
    public void ADeploymentStillRunningExplainsTheChange()
        => Assert.True(OutOfBandDetector.OverlapsDeployment([(T0.AddMinutes(25), null)], T0, T0.AddMinutes(30)));

    [Fact]
    public void ADeploymentLongBeforeOrAfterTheWindowDoesNot()
    {
        Assert.False(OutOfBandDetector.OverlapsDeployment([(T0.AddHours(-3), T0.AddHours(-2))], T0, T0.AddMinutes(30)));
        Assert.False(OutOfBandDetector.OverlapsDeployment([(T0.AddHours(2), T0.AddHours(3))], T0, T0.AddMinutes(30)));
    }

    [Fact]
    public void ASmallClockGapAtEitherEdgeIsForgiven()
    {
        Assert.True(OutOfBandDetector.OverlapsDeployment([(T0.AddMinutes(-10), T0.AddMinutes(-1))], T0, T0.AddMinutes(30)));
        Assert.True(OutOfBandDetector.OverlapsDeployment([(T0.AddMinutes(31), T0.AddMinutes(33))], T0, T0.AddMinutes(30)));
    }

    [Fact]
    public void NoDeploymentsMeansNothingExplainsTheChange() => Assert.False(OutOfBandDetector.OverlapsDeployment([], T0, T0.AddMinutes(30)));

    [Fact]
    public async Task WithoutAPreviousCompletedPollTheChangeIsNeverCalledOutOfBand()
    {
        var (taskId, targetId) = await Seed();
        await using var db = _app.CreateDbContext();
        Assert.False(await OutOfBandDetector.IsOutOfBandAsync(db, targetId, taskId, T0, CancellationToken.None));
    }

    [Fact]
    public async Task AChangeWithNoOverlappingApplyIsOutOfBandAndADryRunDoesNotExcuseIt()
    {
        var (taskId, targetId) = await Seed();
        await AddRun(taskId, T0.AddMinutes(-60), "Published");
        await AddDeployment(targetId, DeployMode.DryRunTransaction, T0.AddMinutes(-30), T0.AddMinutes(-29));
        await using var db = _app.CreateDbContext();
        Assert.True(await OutOfBandDetector.IsOutOfBandAsync(db, targetId, taskId, T0, CancellationToken.None));
    }

    [Fact]
    public async Task AnApplyOrRollbackOnTheSameTargetInTheWindowExplainsTheChange()
    {
        var (taskId, targetId) = await Seed();
        await AddRun(taskId, T0.AddMinutes(-60), "NoChange");
        await AddDeployment(targetId, DeployMode.Apply, T0.AddMinutes(-30), T0.AddMinutes(-29));
        await using var db = _app.CreateDbContext();
        Assert.False(await OutOfBandDetector.IsOutOfBandAsync(db, targetId, taskId, T0, CancellationToken.None));
    }

    [Fact]
    public async Task ADeploymentOnAnotherTargetDoesNotExplainIt()
    {
        var (taskId, targetId) = await Seed();
        await AddRun(taskId, T0.AddMinutes(-60), "Published");
        await AddDeployment(Guid.NewGuid(), DeployMode.Apply, T0.AddMinutes(-30), T0.AddMinutes(-29));
        await using var db = _app.CreateDbContext();
        Assert.True(await OutOfBandDetector.IsOutOfBandAsync(db, targetId, taskId, T0, CancellationToken.None));
    }

    [Fact]
    public async Task AFailedPollInBetweenDoesNotMoveTheWindow()
    {
        var (taskId, targetId) = await Seed();
        await AddRun(taskId, T0.AddHours(-5), "Published");
        await AddRun(taskId, T0.AddMinutes(-10), "Failed");
        // Applied three hours ago: inside the window that opens at the last *good* poll, five hours ago.
        await AddDeployment(targetId, DeployMode.Apply, T0.AddHours(-3), T0.AddHours(-3).AddMinutes(1));
        await using var db = _app.CreateDbContext();
        Assert.False(await OutOfBandDetector.IsOutOfBandAsync(db, targetId, taskId, T0, CancellationToken.None));
    }

    private async Task<(Guid TaskId, Guid TargetId)> Seed()
    {
        await using var db = _app.CreateDbContext();
        var target = new Target { Name = "MES" };
        var task = new SchemaPollingTask { TargetId = target.Id };
        db.AddRange(target, task);
        await db.SaveChangesAsync();
        return (task.Id, target.Id);
    }

    private async Task AddRun(Guid taskId, DateTime startedAt, string status)
    {
        await using var db = _app.CreateDbContext();
        db.SchemaPollingRuns.Add(new SchemaPollingRun { TaskId = taskId, StartedAtUtc = startedAt, ScheduledAtUtc = startedAt, Status = status });
        await db.SaveChangesAsync();
    }

    private async Task AddDeployment(Guid targetId, DeployMode mode, DateTime start, DateTime? finish)
    {
        await using var db = _app.CreateDbContext();
        var deployment = new Deployment { Mode = mode, TargetIds = [targetId], Status = DeploymentStatuses.Succeeded };
        db.Deployments.Add(deployment);
        db.DeploymentTargetStatuses.Add(new DeploymentTargetStatus { DeploymentId = deployment.Id, TargetId = targetId, StartedAt = start, FinishedAt = finish });
        await db.SaveChangesAsync();
    }

    public void Dispose() => _app.Dispose();
}
