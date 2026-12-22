using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace SqlDeploy.Api.Tests;

public sealed class SqlPackageFactAttribute : FactAttribute
{
    public SqlPackageFactAttribute() => Skip = SqlServerQualification.SkipReason ??
        (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQLPACKAGE"))
            ? "Requires an explicitly configured SqlPackage executable with unattended integrated authentication." : null);
}

public sealed class SqlServerP1QualificationTests(ITestOutputHelper output)
{
    [SqlServerFact]
    [Trait("Qualification","SqlServer")]
    public async Task RecordsRealEngineVersionWithoutIdentifyingHostOrCredentials()
    {
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        var details=await EngineDetailsAsync(database.ConnectionString);
        Assert.Matches(@"^\d+(\.\d+){1,3}$",details.Version);
        Assert.True(details.Edition>0);
        Report("engine.json",new { productVersion=details.Version, engineEdition=details.Edition });
    }

    [SqlPackageFact]
    [Trait("Qualification","SqlPackage")]
    public async Task CompareExportersOnSameRepresentativeSchemaWithIntegratedAuthentication()
    {
        var configured=SqlServerQualification.Connection;
        var source=new SqlConnectionStringBuilder(configured);
        // Never put a caller's secret, token, or original connection string on a command line.
        // This comparison deliberately supports only a pre-authorized Windows identity.
        Assert.True(source.IntegratedSecurity && string.IsNullOrEmpty(source.UserID) && string.IsNullOrEmpty(source.Password)
            && source.Authentication==SqlAuthenticationMethod.NotSpecified,
            "Exporter qualification requires unattended Windows integrated authentication; SQL/password/token flows are not supported.");
        var executable=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQLPACKAGE")!;
        Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable),"Configure a trusted absolute SqlPackage executable path.");
        using var scratch=new TempFolder();
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await database.ExecuteAsync("CREATE SCHEMA p1 AUTHORIZATION dbo;");
        await database.ExecuteAsync("CREATE TYPE p1.SampleAlias FROM int NULL;");
        await database.ExecuteAsync("CREATE TYPE p1.SampleRows AS TABLE (Id int NOT NULL);");
        await database.ExecuteAsync("CREATE SEQUENCE p1.SampleSequence AS int START WITH 1 INCREMENT BY 1;");
        await database.ExecuteAsync("CREATE TABLE p1.SampleTable(Id int NOT NULL PRIMARY KEY, Qty int NULL CHECK(Qty >= 0)); CREATE INDEX IX_SampleQty ON p1.SampleTable(Qty);");
        await database.ExecuteAsync("CREATE VIEW p1.SampleView AS SELECT Id, Qty FROM p1.SampleTable;");
        await database.ExecuteAsync("CREATE PROCEDURE p1.SampleProcedure AS SELECT Id FROM p1.SampleTable;");
        await database.ExecuteAsync("CREATE FUNCTION p1.SampleFunction() RETURNS int AS BEGIN RETURN 1; END;");
        await database.ExecuteAsync("CREATE TRIGGER p1.SampleTrigger ON p1.SampleTable AFTER INSERT AS BEGIN SET NOCOUNT ON; END;");
        await database.ExecuteAsync("CREATE SYNONYM p1.SampleSynonym FOR p1.SampleTable;");

        var objects=new[]{("Schema","","p1"),("Table","p1","SampleTable"),("View","p1","SampleView"),
            ("StoredProcedure","p1","SampleProcedure"),("Function","p1","SampleFunction"),("Trigger","p1","SampleTrigger"),
            ("Sequence","p1","SampleSequence"),("Synonym","p1","SampleSynonym"),("UserDefinedType","p1","SampleAlias"),("TableType","p1","SampleRows")};
        var expected=objects.Select(o=>(Key:$"{o.Item1}|{o.Item2}|{o.Item3}",Name:o.Item3)).ToArray();
        var version=await RunToolAsync(executable,["/Version"],versionOnly:true);
        // Construct a new credential-free source string using only the necessary
        // endpoint, database, integrated authentication and existing TLS policy.
        var live=new SqlConnectionStringBuilder(database.ConnectionString);
        var auth=new SqlConnectionStringBuilder { DataSource=live.DataSource,InitialCatalog=live.InitialCatalog,
            IntegratedSecurity=true,Encrypt=live.Encrypt,TrustServerCertificate=live.TrustServerCertificate };
        var first=await CaptureAsync("first");
        var repeat=await CaptureAsync("repeat");
        await database.ExecuteAsync("ALTER TABLE p1.SampleTable ADD ReorderPoint int NULL;");
        var changed=await CaptureAsync("changed");
        var details=await EngineDetailsAsync(database.ConnectionString);
        var coverage=expected.Select(o=>new
        {
            objectKey=o.Key,
            inProcess=first.Internal.ContainsKey(o.Key),
            sqlPackage=first.Package.ContainsKey(o.Key),
            inProcessRepeatable=Stable(first.Internal,repeat.Internal,o.Key),
            sqlPackageRepeatable=Stable(first.Package,repeat.Package,o.Key)
        }).ToArray();
        const string table="Table|p1|SampleTable";
        var internalChange=first.Internal.TryGetValue(table,out var internalHash) && changed.Internal.TryGetValue(table,out var changedInternal) && internalHash!=changedInternal;
        var packageChange=first.Package.TryGetValue(table,out var packageHash) && changed.Package.TryGetValue(table,out var changedPackage) && packageHash!=changedPackage;
        Report("exporters.json",new {
            productVersion=details.Version,engineEdition=details.Edition,sqlPackageVersion=version,
            authentication="Windows integrated, unattended, no secrets on command line",
            scope="synthetic catalog only; DACPAC model elements, not raw archive timestamps",
            coverage,inProcessDetectedChange=internalChange,sqlPackageDetectedChange=packageChange,
            decision="Review measured coverage and stability on the representative intended target before changing the exporter."
        });
        Assert.All(coverage,c=>Assert.True(c.inProcess,$"In-process reader missed declared object {c.objectKey}"));
        // Coverage differences are evidence (not an automatic exporter decision).
        Assert.True(first.Package.ContainsKey(table),"SqlPackage did not include the expected table.");
        Assert.True(first.Package.ContainsKey("View|p1|SampleView"),"SqlPackage did not include the expected view.");
        Assert.True(internalChange && packageChange,"Both exporters must detect the known table change.");

        async Task<(Dictionary<string,string> Internal,Dictionary<string,string> Package)> CaptureAsync(string suffix)
        {
            var snapshot=await SchemaCompareService.CaptureSchemaAsync(database.ConnectionString,SchemaCompareService.SupportedObjectTypes);
            var inProcess=snapshot.Where(o=>expected.Any(e=>e.Key==o.Key))
                .ToDictionary(o=>o.Key,o=>Hash(o.Value.Definition+"\n"+o.Value.CreateScript),StringComparer.Ordinal);
            var file=Path.Combine(scratch.Path,suffix+".dacpac");
            await RunToolAsync(executable,["/Action:Extract","/TargetFile:"+file,"/SourceConnectionString:"+auth.ConnectionString,
                "/p:ExtractAllTableData=false","/p:VerifyExtraction=true"]);
            using var archive=ZipFile.OpenRead(file);
            using var entry=(archive.GetEntry("model.xml") ?? throw new InvalidOperationException("DACPAC has no model.xml.")).Open();
            var model=XDocument.Load(entry);
            var elements=model.Descendants().Where(x=>x.Name.LocalName=="Element" && x.Attribute("Name") is not null && x.Attribute("Type") is not null).ToArray();
            var package=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var item in expected)
            {
                var qualified=item.Name=="p1" ? "[p1]" : "[p1].["+item.Name+"]";
                var relevant=elements.Where(x=>(string?)x.Attribute("Name")==qualified ||
                    (item.Key.StartsWith("Trigger|",StringComparison.Ordinal) && ((string?)x.Attribute("Name"))?.EndsWith(".["+item.Name+"]",StringComparison.Ordinal)==true))
                    .Select(x=>x.ToString(SaveOptions.DisableFormatting)).Order(StringComparer.Ordinal).ToArray();
                if(relevant.Length>0)package[item.Key]=Hash(string.Join("\n",relevant));
            }
            return(inProcess,package);
        }
    }

    private static bool Stable(Dictionary<string,string> a,Dictionary<string,string> b,string key)
        => a.TryGetValue(key,out var first) && b.TryGetValue(key,out var second) && first==second;
    private static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<(string Version,int Edition)> EngineDetailsAsync(string connectionString)
    {
        await using var connection=new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command=new SqlCommand("SELECT CONVERT(varchar(40),SERVERPROPERTY('ProductVersion')), CONVERT(int,SERVERPROPERTY('EngineEdition'))",connection);
        await using var reader=await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return(reader.GetString(0),reader.GetInt32(1));
    }

    private void Report(string name,object data)
    {
        var json=JsonSerializer.Serialize(data,new JsonSerializerOptions{WriteIndented=true});
        output.WriteLine(json);
        var directory=Environment.GetEnvironmentVariable("SQLDEPLOY_QUALIFICATION_REPORT_DIRECTORY");
        if(!string.IsNullOrWhiteSpace(directory))
        {
            // The qualification runner creates this dedicated output directory.
            Assert.True(Directory.Exists(directory));
            File.WriteAllText(Path.Combine(directory,name),json);
        }
    }

    private static async Task<string> RunToolAsync(string executable,string[] arguments,bool versionOnly=false)
    {
        var start=new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
        start.Environment["DACFX_TELEMETRY_OPTOUT"]="1";
        foreach(var argument in arguments)start.ArgumentList.Add(argument);
        using var process=Process.Start(start) ?? throw new InvalidOperationException("SqlPackage could not start.");
        var stdout=process.StandardOutput.ReadToEndAsync();
        var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try{await process.WaitForExitAsync(timeout.Token);}
        catch(OperationCanceledException){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();throw new TimeoutException("SqlPackage did not complete in two minutes.");}
        var response=await stdout;
        _=await stderr; // Never include tool output or connection metadata in exceptions or public reports.
        Assert.True(process.ExitCode==0,$"SqlPackage returned exit code {process.ExitCode}; inspect privately on the disposable host.");
        if(!versionOnly)return "";
        var version=System.Text.RegularExpressions.Regex.Match(response,@"\b\d+(?:\.\d+){2,3}\b");
        Assert.True(version.Success,"SqlPackage did not report a numeric version.");
        return version.Value;
    }
}
