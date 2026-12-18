using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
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

    [Fact]
    public void DiscoveryUsesOnlyTheRequestedEndpointAndExplicitCredential()
    {
        var settings = DatabaseDiscovery.ConnectionSettings(
            "Server=sql.example.test;User ID=reader;Password=fixture;AttachDBFilename=ignored;Connect Timeout=120");
        var roundTrip = new SqlConnectionStringBuilder(settings.ConnectionString);

        Assert.Equal("sql.example.test", roundTrip.DataSource);
        Assert.Equal("", roundTrip.InitialCatalog);
        Assert.Equal(SqlAuthenticationMethod.NotSpecified, roundTrip.Authentication);
        Assert.Equal("reader", roundTrip.UserID);
        Assert.Equal("fixture", roundTrip.Password);
        Assert.Equal("", roundTrip.AttachDBFilename);
        Assert.InRange(roundTrip.ConnectTimeout, 1, 10);
        Assert.False(roundTrip.Pooling);
        Assert.Equal(WorkspacePermission.ManageConnections | WorkspacePermission.Query,
            WorkspaceAuthorizationFilter.Required("Targets", "DiscoverDatabases", "POST"));
    }

    [Fact]
    public void AzureDiscoveryUsesValidatedTlsAndDoesNotUseAmbientEntraCredentials()
    {
        var settings = DatabaseDiscovery.ConnectionSettings(
            "Server=sample.database.windows.net;Database=Inventory;Authentication=Active Directory Service Principal;User ID=app;Password=fixture;Encrypt=False;TrustServerCertificate=True");
        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryServicePrincipal, settings.Authentication);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, settings.Encrypt);
        Assert.False(settings.TrustServerCertificate);
        Assert.Throws<ArgumentException>(() => DatabaseDiscovery.ConnectionSettings(
            "Server=sample.database.windows.net;Authentication=Active Directory Default"));
    }
}
