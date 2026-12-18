using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationParserTests
{
    [Theory]
    [InlineData("0001_create_users.sql", "0001")]
    [InlineData("hotfix.sql", "hotfix.sql")]
    [InlineData(@"C:\site\Migrations\0002_add_index.sql", "0002")]
    public void VersionIsTheFileNameTextBeforeTheFirstUnderscore(string file, string expected)
        => Assert.Equal(expected, MigrationParser.VersionOf(file));

    [Fact]
    public void LoadedMigrationsKeepTheirFileNameSoTheyCanBeListedAndPicked()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"migration-parser-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "0001_first.sql"), "-- +migrate Up\nSELECT 1;\n-- +migrate Down\nSELECT 0;");
            File.WriteAllText(Path.Combine(dir, "0002_second.sql"), "SELECT 2;");

            var loaded = new MigrationParser().Load(dir);

            Assert.Equal(["0001_first.sql", "0002_second.sql"], loaded.Select(m => m.FileName));
            Assert.Equal(["0001", "0002"], loaded.Select(m => m.Version));
            Assert.NotEmpty(loaded[0].DownSql);
            Assert.Empty(loaded[1].DownSql);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
