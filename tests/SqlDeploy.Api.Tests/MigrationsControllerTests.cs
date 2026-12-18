using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationsControllerTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly MigrationsController _controller;

    public MigrationsControllerTests() => _controller = new MigrationsController(new TestWebEnvironment(_folder.Path), new MigrationParser());

    private const string Content = "-- +migrate Up\nCREATE TABLE dbo.A (Id int);\n-- +migrate Down\nDROP TABLE dbo.A;";

    [Fact]
    public void SaveWritesANewMigrationAndReportsItsVersion()
    {
        var saved = Assert.IsType<MigrationUploadView>(Assert.IsType<OkObjectResult>(_controller.Save(new SaveMigrationRequest("0007_add_a.sql", Content))).Value);
        Assert.Equal(("0007_add_a.sql", "0007"), (saved.File, saved.Version));
        Assert.Equal(Content, File.ReadAllText(Path.Combine(_folder.Migrations, "0007_add_a.sql")));
    }

    [Fact]
    public void ASqlExtensionIsAddedAndPathPartsAreStripped()
    {
        var saved = Assert.IsType<MigrationUploadView>(Assert.IsType<OkObjectResult>(_controller.Save(new SaveMigrationRequest("..\\..\\evil/0008_x", Content))).Value);
        Assert.Equal("0008_x.sql", saved.File);
        Assert.True(File.Exists(Path.Combine(_folder.Migrations, "0008_x.sql")));
        Assert.False(File.Exists(Path.Combine(_folder.Path, "0008_x.sql")));
    }

    [Fact]
    public void SaveRefusesToOverwriteAnExistingFileOrReuseAVersion()
    {
        _controller.Save(new SaveMigrationRequest("0007_add_a.sql", Content));
        Assert.IsType<ConflictObjectResult>(_controller.Save(new SaveMigrationRequest("0007_add_a.sql", Content)));
        var sameVersion = Assert.IsType<ConflictObjectResult>(_controller.Save(new SaveMigrationRequest("0007_other.sql", Content)));
        Assert.Contains("0007_add_a.sql", sameVersion.Value!.ToString());
        Assert.Single(Directory.GetFiles(_folder.Migrations));
    }

    [Fact]
    public void OverwriteReplacesTheFileWhenAskedExplicitly()
    {
        _controller.Save(new SaveMigrationRequest("0007_add_a.sql", Content));
        Assert.IsType<OkObjectResult>(_controller.Save(new SaveMigrationRequest("0007_add_a.sql", "SELECT 2;", Overwrite: true)));
        Assert.Equal("SELECT 2;", File.ReadAllText(Path.Combine(_folder.Migrations, "0007_add_a.sql")));
    }

    [Theory]
    [InlineData("", "SELECT 1;")]
    [InlineData("   ", "SELECT 1;")]
    [InlineData("0001_a.sql", "")]
    [InlineData("0001_a.sql", "   ")]
    [InlineData(".hidden.sql", "SELECT 1;")]
    public void SaveRejectsMissingNameOrContent(string fileName, string content)
        => Assert.IsType<BadRequestObjectResult>(_controller.Save(new SaveMigrationRequest(fileName, content)));

    [Fact]
    public void LintReturnsFindingsPerMigrationAndCanFilterByVersion()
    {
        _folder.Write("0001_risky.sql", "-- +migrate Up\nDROP TABLE dbo.A;\n-- +migrate Down\nSELECT 1;");
        _folder.Write("0002_clean.sql", "-- +migrate Up\nSELECT 1;\n-- +migrate Down\nSELECT 0;");

        var all = Assert.IsAssignableFrom<MigrationLintView[]>(Assert.IsType<OkObjectResult>(_controller.Lint(null)).Value);
        Assert.Equal(["0001", "0002"], all.Select(m => m.Version));
        Assert.Equal(LintSeverities.High, all[0].Worst);
        Assert.Null(all[1].Worst);
        Assert.Empty(all[1].Findings);

        var one = Assert.IsAssignableFrom<MigrationLintView[]>(Assert.IsType<OkObjectResult>(_controller.Lint(["0002"])).Value);
        Assert.Equal("0002", Assert.Single(one).Version);
    }

    [Fact]
    public void AdaptReturnsTheRewrittenScriptWithoutSavingAnything()
    {
        var request = new AdaptMigrationRequest("USE [Shop];\nBEGIN TRAN;\nSELECT 1;\nCOMMIT;", "0009_wrapped.sql");
        var result = Assert.IsType<MigrationAdaptation>(Assert.IsType<OkObjectResult>(_controller.Adapt(request)).Value);

        Assert.True(result.Changed);
        Assert.True(result.Deployable);
        Assert.Equal(MigrationTransactionMode.Atomic, result.Mode);
        Assert.DoesNotContain("BEGIN TRAN;", result.Sql);
        Assert.False(Directory.Exists(_folder.Migrations) && Directory.GetFiles(_folder.Migrations).Length > 0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AdaptRejectsAnEmptyScript(string content)
        => Assert.IsType<BadRequestObjectResult>(_controller.Adapt(new AdaptMigrationRequest(content)));

    private MigrationScriptView Read(string fileName) => Assert.IsType<MigrationScriptView>(
        Assert.IsType<OkObjectResult>(_controller.GetByFile(fileName)).Value);

    [Fact]
    public void ReadReturnsTheWholeScriptAndUpdatePreservesItsIdentity()
    {
        _folder.Write("0007_add_a.sql", Content);
        var original = Read("0007_add_a.sql");
        Assert.Equal(Content, original.Content);
        Assert.Equal(("0007_add_a.sql", "0007"), (original.File, original.Version));
        Assert.Equal(original.Revision, Read(original.File).Revision);

        const string replacement = "-- +migrate Up\nSELECT 2;\n-- +migrate Down\nSELECT 1;";
        var updated = Assert.IsType<MigrationScriptView>(Assert.IsType<OkObjectResult>(
            _controller.Update(original.File, new UpdateMigrationRequest(replacement, original.Revision))).Value);
        Assert.Equal((original.File, original.Version), (updated.File, updated.Version));
        Assert.Equal(replacement, File.ReadAllText(Path.Combine(_folder.Migrations, original.File)));
        Assert.NotEqual(original.Revision, updated.Revision);
        Assert.Equal(updated.Revision, Read(original.File).Revision);
        var parsed = Assert.Single(new MigrationParser().Load(_folder.Migrations));
        Assert.Equal("SELECT 2;", parsed.UpSql);
        Assert.Equal("SELECT 1;", parsed.DownSql);
        Assert.Single(Directory.GetFiles(_folder.Migrations));
    }

    [Fact]
    public void DeleteRemovesOnlyTheSelectedFile()
    {
        _folder.Write("0007_add_a.sql", Content);
        _folder.Write("0008_other.sql", "SELECT 8;");
        var script = Read("0007_add_a.sql");
        Assert.IsType<NoContentResult>(_controller.Delete(script.File, script.Revision));
        Assert.False(File.Exists(Path.Combine(_folder.Migrations, script.File)));
        Assert.Equal("SELECT 8;", File.ReadAllText(Path.Combine(_folder.Migrations, "0008_other.sql")));
        Assert.IsType<NotFoundObjectResult>(_controller.GetByFile(script.File));
        Assert.IsType<NotFoundObjectResult>(_controller.Delete(script.File, script.Revision));
        Assert.IsType<NotFoundObjectResult>(_controller.Update(script.File, new UpdateMigrationRequest(Content, script.Revision)));
    }

    [Fact]
    public void StaleEditsAndDeletesDoNotLoseAChangeMadeByAnotherUser()
    {
        _folder.Write("0007_add_a.sql", Content);
        var script = Read("0007_add_a.sql");
        // The existing upload/save endpoints and filesystem edits also change the revision.
        _controller.Save(new SaveMigrationRequest(script.File, "SELECT 99;", Overwrite: true));
        Assert.IsType<ConflictObjectResult>(_controller.Update(script.File, new UpdateMigrationRequest("SELECT 2;", script.Revision)));
        Assert.IsType<ConflictObjectResult>(_controller.Delete(script.File, script.Revision));
        Assert.Equal("SELECT 99;", Read(script.File).Content);
    }

    [Theory]
    [InlineData("../outside.sql")]
    [InlineData("..\\outside.sql")]
    [InlineData("C:\\outside.sql")]
    [InlineData("/tmp/outside.sql")]
    [InlineData(".hidden.sql")]
    [InlineData("script.txt")]
    [InlineData("script.sql:stream.sql")]
    [InlineData("script.sql ")]
    [InlineData("")]
    public void FileCrudRejectsPathsAndNonSqlFiles(string name)
    {
        Assert.IsType<BadRequestObjectResult>(_controller.GetByFile(name));
        Assert.IsType<BadRequestObjectResult>(_controller.Update(name, new UpdateMigrationRequest(Content, "revision")));
        Assert.IsType<BadRequestObjectResult>(_controller.Delete(name, "revision"));
    }

    [Fact]
    public void InvalidUpdatesLeaveTheOriginalScriptIntact()
    {
        _folder.Write("0007_add_a.sql", Content);
        var script = Read("0007_add_a.sql");
        Assert.IsType<BadRequestObjectResult>(_controller.Update(script.File, new UpdateMigrationRequest("  ", script.Revision)));
        Assert.IsType<BadRequestObjectResult>(_controller.Update(script.File, new UpdateMigrationRequest("SELECT 2;", "")));
        Assert.IsType<BadRequestObjectResult>(_controller.Update(script.File, new UpdateMigrationRequest(new string('x', 10 * 1024 * 1024 + 1), script.Revision)));
        Assert.IsType<BadRequestObjectResult>(_controller.Delete(script.File, null));
        Assert.Equal(Content, Read(script.File).Content);
    }

    [Fact]
    public async Task LoadingMigrationsWhileFilesAreSavedAndDeletedNeverReadsAMissingOrPartialFile()
    {
        var parser = new MigrationParser();
        _folder.Write("0008_stable.sql", Content);
        await Task.WhenAll(Task.Run(() => {
            for (var i = 0; i < 50; i++)
            {
                _controller.Save(new SaveMigrationRequest("0007_add_a.sql", Content));
                var script = Read("0007_add_a.sql");
                Assert.IsType<NoContentResult>(_controller.Delete(script.File, script.Revision));
            }
        }), Task.Run(() => {
            for (var i = 0; i < 100; i++)
            {
                var migrations = parser.Load(_folder.Migrations);
                Assert.NotEmpty(migrations);
                foreach (var migration in migrations)
                {
                    Assert.Equal("CREATE TABLE dbo.A (Id int);", migration.UpSql);
                    Assert.Equal("DROP TABLE dbo.A;", migration.DownSql);
                }
            }
        }));
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void MetadataGroupsAndNumericallyOrdersScriptsWithoutChangingSqlHashesOrIds()
    {
        _controller.Save(new("0001_later.sql", Content));
        _controller.Save(new("0002_first.sql", Content));
        var before = new MigrationParser().Load(_folder.Migrations).ToDictionary(m => m.Version);
        var first = Read("0001_later.sql"); var second = Read("0002_first.sql");
        Assert.IsType<OkObjectResult>(_controller.UpdateMetadata(new([
            new(first.File, first.Revision, new(" Orders ", " 1.0 ", 10)),
            new(second.File, second.Revision, new("Orders", "1.0", 2))])));
        var parsed = new MigrationParser().Load(_folder.Migrations);
        Assert.Equal(new[] { "0002", "0001" }, parsed.Select(m => m.Version));
        Assert.All(parsed, m => { Assert.Equal(before[m.Version].Sha256, m.Sha256); Assert.Equal("Orders", m.Topic); Assert.Equal("1.0", m.ReleaseVersion); });
        Assert.Equal(Content, Read(first.File).Content);
        Assert.NotEqual(first.Revision, Read(first.File).Revision);
        Assert.IsType<ConflictObjectResult>(_controller.Update(first.File, new(Content, first.Revision)));
        Assert.IsType<ConflictObjectResult>(_controller.Delete(first.File, first.Revision));
        // A restart (fresh controller/parser) reads the saved grouping.
        var restarted = new MigrationsController(new TestWebEnvironment(_folder.Path), new MigrationParser());
        var list = Assert.IsType<MigrationFileView[]>(Assert.IsType<OkObjectResult>(restarted.List()).Value);
        Assert.Equal(new[] { 2, 10 }, list.Select(m => m.Step));
        Assert.All(list, m => Assert.NotEmpty(m.Revision));
    }

    [Fact]
    public void BulkMetadataIsAllOrNothingForStaleMissingAndInvalidScripts()
    {
        _controller.Save(new("0001_a.sql", Content)); _controller.Save(new("0002_b.sql", Content));
        var first = Read("0001_a.sql"); var second = Read("0002_b.sql");
        var value = new MigrationMetadata("Topic", "v2", 1);
        Assert.IsType<ConflictObjectResult>(_controller.UpdateMetadata(new([new(first.File, first.Revision, value), new(second.File, "stale", value)])));
        Assert.IsType<NotFoundObjectResult>(_controller.UpdateMetadata(new([new(first.File, first.Revision, value), new("0003_missing.sql", "x", value)])));
        Assert.IsType<BadRequestObjectResult>(_controller.UpdateMetadata(new([new(first.File, first.Revision, value with { Step = -1 })])));
        Assert.IsType<BadRequestObjectResult>(_controller.UpdateMetadata(new([new("../outside.sql", "x", value)])));
        Assert.IsType<BadRequestObjectResult>(_controller.UpdateMetadata(new([new(first.File, first.Revision, value), new(first.File, first.Revision, value)])));
        Assert.Equal(first, Read(first.File)); Assert.Equal(second, Read(second.File));
        Assert.IsType<OkObjectResult>(_controller.Update(first.File, new(Content, first.Revision, value)));
        var updated = Read(first.File);
        Assert.Equal(("Topic", "v2", 1), (updated.Topic, updated.ReleaseVersion, updated.Step));
        Assert.IsType<OkObjectResult>(_controller.UpdateMetadata(new([new(first.File, updated.Revision, MigrationMetadata.Empty)])));
        Assert.Equal(first, Read(first.File));
    }
}
