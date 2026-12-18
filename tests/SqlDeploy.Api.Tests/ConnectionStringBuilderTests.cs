using System.Text.Json;
using Microsoft.Data.SqlClient;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ConnectionStringBuilderTests
{
    [Fact]
    public void BrowserBuilderValuesRoundTripThroughTheActualSqlClientParser()
    {
        using var fixtures = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "connection-strings.json")));
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var fields = fixture.GetProperty("fields");
            var parsed = new SqlConnectionStringBuilder(fixture.GetProperty("connectionString").GetString());
            Assert.Equal(fields.GetProperty("server").GetString()!.Trim(), parsed.DataSource);
            Assert.Equal(fields.GetProperty("database").GetString()!.Trim(), parsed.InitialCatalog);
            Assert.Equal(fields.GetProperty("connectTimeout").GetInt32(), parsed.ConnectTimeout);
            Assert.Equal(fields.GetProperty("trustServerCertificate").GetBoolean(), parsed.TrustServerCertificate);
            Assert.Equal(fields.GetProperty("encrypt").GetBoolean(), parsed.Encrypt == SqlConnectionEncryptOption.Mandatory);
            var windows = fields.GetProperty("authentication").GetString() == "windows";
            Assert.Equal(windows, parsed.IntegratedSecurity);
            Assert.Equal(windows ? "" : fields.GetProperty("username").GetString(), parsed.UserID);
            Assert.Equal(windows ? "" : fields.GetProperty("password").GetString(), parsed.Password);
        }
    }
}
