using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using Xunit;

namespace SqlDeploy.Api.Tests;

// The GitHub Actions example is copied by users, so its own script block is what
// runs here: against the HTTP API, with a service token and a real database.
public sealed class CiExampleSqlTests
{
    private sealed class PwshSqlServerFactAttribute : FactAttribute
    {
        public PwshSqlServerFactAttribute() => Skip = SqlServerQualification.SkipReason ?? (Pwsh is null ? "Requires PowerShell 7 (pwsh) on PATH." : null);
    }

    private static string? Pwsh => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(folder => folder.Length > 0)
        .SelectMany(folder => new[] { Path.Combine(folder, "pwsh"), Path.Combine(folder, "pwsh.exe") }).FirstOrDefault(File.Exists);

    private static string Examples
    {
        get
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "examples", "ci"))) folder = folder.Parent;
            return Path.Combine(folder?.FullName ?? throw new DirectoryNotFoundException("examples/ci"), "examples", "ci");
        }
    }

    // The lines of the only "run: |" block, without their indentation.
    private static string RunBlock()
    {
        var lines = File.ReadAllLines(Path.Combine(Examples, "github-actions.yml"));
        var start = Array.FindIndex(lines, line => line.TrimEnd().EndsWith("run: |"));
        Assert.Equal(start, Array.FindLastIndex(lines, line => line.Contains("run:")));
        var indent = lines[start].Length - lines[start].TrimStart().Length + 2;
        return string.Join('\n', lines.Skip(start + 1).TakeWhile(line => line.Trim().Length == 0 || line.StartsWith(new string(' ', indent))).Select(line => line.Length > indent ? line[indent..] : ""));
    }

    [PwshSqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task TheWorkflowWaitsForAPersonAndARetryResumesTheSameDeployment()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Target");
        await pipeline.MigrationAsync("0100_ci.sql", "CREATE TABLE dbo.FromCi(Id int NOT NULL);");
        await pipeline.StartWorkerAsync();
        var saved = await pipeline.Admin.PutAsJsonAsync($"/api/workspace/profiles/{id}", new { name = "CI", purpose = "ReadWrite", connectionString = database.ConnectionString, isService = true, allowBackgroundUse = true, disabled = false });
        saved.EnsureSuccessStatusCode();
        var profile = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var identity = await pipeline.PostAsync(pipeline.Admin, "/api/automation/identities", new
        {
            name = "GitHub", targetIds = new[] { id }, permissions = "View, Query, Deploy", expiresAtUtc = DateTime.UtcNow.AddMinutes(30)
        });
        var token = identity.GetProperty("token").GetString()!;

        using var checkout = new TempFolder();
        var ci = Directory.CreateDirectory(Path.Combine(checkout.Path, "examples", "ci")).FullName;
        File.Copy(Path.Combine(Examples, "submit-release.ps1"), Path.Combine(ci, "submit-release.ps1"));
        await File.WriteAllTextAsync(Path.Combine(ci, "release-request.json"), JsonSerializer.Serialize(new { name = "CI", versions = new[] { "0100" }, sourceRevision = "test" }));
        await File.WriteAllTextAsync(Path.Combine(ci, "plan-request.json"), JsonSerializer.Serialize(new { mode = "Apply", targetIds = new[] { id }, profileSelections = new Dictionary<Guid, Guid> { [id] = profile } }));
        // GitHub runs a pwsh step as a script file with this first line.
        var step = Path.Combine(checkout.Path, "step.ps1");
        await File.WriteAllTextAsync(step, "$ErrorActionPreference = 'stop'\n" + RunBlock());
        var evidence = Path.Combine(checkout.Path, "evidence.json");

        async Task<(int Exit, string Output)> RunAsync(Func<Task>? whileWaiting = null)
        {
            var start = new ProcessStartInfo(Pwsh!, ["-NoProfile", "-NonInteractive", "-Command", $". '{step}'"]) { WorkingDirectory = checkout.Path, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment["SQLDEPLOY_CI_TOKEN"] = token;
            start.Environment["SQLDEPLOY_URL"] = pipeline.Address.ToString();
            start.Environment["SQLDEPLOY_WORKSPACE"] = pipeline.Workspace;
            start.Environment["SQLDEPLOY_RUN_KEY"] = "github-1234";
            start.Environment["SQLDEPLOY_EVIDENCE_FILE"] = evidence;
            using var process = Process.Start(start)!;
            var output = Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            try
            {
                if (whileWaiting is not null) await whileWaiting();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            return (process.ExitCode, string.Join('\n', await output));
        }

        Guid deployment = default;
        var first = await RunAsync(async () =>
        {
            for (var tries = 0; tries < 300 && deployment == default; tries++)
            {
                await Task.Delay(100);
                deployment = await pipeline.ReadAsync(db => db.Deployments.IgnoreQueryFilters().Select(d => d.Id).FirstOrDefaultAsync());
            }
            // It waits: nothing has run, and its own token may not approve.
            Assert.Equal("PendingApproval", await pipeline.StatusAsync(deployment));
            using var client = new HttpClient { BaseAddress = pipeline.Address };
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            Assert.False((await client.PostAsync($"/api/deployments/{deployment}/approve", null)).IsSuccessStatusCode);
            Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'FromCi'"));
            await pipeline.ApproveAsync(deployment);
        });
        Assert.True(first.Exit == 0, first.Output);
        Assert.DoesNotContain(token, first.Output);
        Assert.Equal(1, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'FromCi'"));
        var document = JsonDocument.Parse(await File.ReadAllTextAsync(evidence)).RootElement;
        Assert.NotEmpty(document.GetProperty("approvals").EnumerateArray());
        Assert.DoesNotContain(token, document.GetRawText());

        // "Re-run jobs" repeats the step with the same run ID.
        var again = await RunAsync();
        Assert.True(again.Exit == 0, again.Output);
        Assert.Contains(deployment.ToString(), again.Output);
        Assert.Equal(1, await pipeline.ReadAsync(db => db.Deployments.IgnoreQueryFilters().CountAsync()));
    }
}
