using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class ReleaseService
{
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    internal static readonly string[] ParameterTypes = ["Int", "BigInt", "Decimal", "Bit", "NVarChar", "UniqueIdentifier", "DateTime2"];

    public static async Task<ReleaseBundle> FreezeAsync(AppDbContext db, MigrationParser parser, string path, FreezeReleaseRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200 || request.SourceRevision?.Length > 512)
            throw new InvalidOperationException("Use a release name of at most 200 characters and a source revision of at most 512 characters.");
        if (request.ParentReleaseId.HasValue && !await db.ReleaseBundles.AnyAsync(r => r.Id == request.ParentReleaseId))
            throw new InvalidOperationException("The parent release is unavailable.");
        var all = parser.Load(path);
        if (all.GroupBy(m => m.Version, StringComparer.Ordinal).Any(g => g.Count() > 1)) throw new InvalidOperationException("Migration IDs must be unique.");
        var versions = request.Versions?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        if (versions.Except(all.Select(m => m.Version), StringComparer.Ordinal).Any()) throw new InvalidOperationException("A selected migration is missing. Refresh before freezing a release.");
        var selected = all.Where(m => versions.Length == 0 || versions.Contains(m.Version, StringComparer.Ordinal)).ToArray();
        if (selected.Length == 0 || selected.Any(m => string.IsNullOrWhiteSpace(m.UpSql))) throw new InvalidOperationException("A release needs at least one nonempty migration.");
        var parameters = request.Parameters ?? [];
        ValidateParameters(parameters);
        var dependencies = request.Dependencies ?? [];
        foreach (var dependency in dependencies) {
            var index = Array.FindIndex(selected, m => m.Version == dependency.Version);
            if (index < 0 || dependency.Requires is null || dependency.Requires.Any(version => !selected.Take(index).Any(m => m.Version == version)))
                throw new InvalidOperationException("Dependencies must name earlier migrations in the frozen release order.");
        }
        var assertions = request.Assertions ?? [];
        var prerequisites=request.Prerequisites ?? [];
        if(prerequisites.Length>100 || prerequisites.Select(p=>p.Id).Distinct(StringComparer.Ordinal).Count()!=prerequisites.Length || prerequisites.Any(p=>string.IsNullOrWhiteSpace(p.Id) || p.Id.Length>100 || p.Name is null || p.Name.Length>512
            || p.Kind is not ("Permission" or "ObjectExists" or "DatabaseName") || p.Scope is not ("DATABASE" or "SCHEMA" or "OBJECT")
            || p.Kind=="Permission" && (string.IsNullOrWhiteSpace(p.Permission) || p.Permission.Length>128 || !p.Permission.All(c=>char.IsAsciiLetter(c)||c==' '))))
            throw new InvalidOperationException("Declare bounded, unique permission, object-existence or database-name prerequisites.");
        var schemaKeys=request.SchemaPreconditionKeys ?? [];
        if(schemaKeys.Length>500 || schemaKeys.Any(key=>string.IsNullOrWhiteSpace(key) || key.Split('|',3) is not {Length:3} parts || !SchemaCompareService.SupportedObjectTypes.Contains(parts[0]) || parts[1].Length>128 || parts[2].Length is 0 or >128))
            throw new InvalidOperationException("Schema preconditions must name up to 500 supported Type|Schema|Name keys.");
        if(request.ExpectedSchema is {} expected && (expected.Length>500 || expected.Any(s=>s is null || !schemaKeys.Contains(s.Key) || s.Comparison!="Exact SQL; normalized line endings" || (s.Exists? s.Sha256 is null || !Regex.IsMatch(s.Sha256,"^[a-f0-9]{64}\\z"):s.Sha256 is not null)) || expected.Select(s=>s.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=expected.Length))throw new InvalidOperationException("Release schema expectations must bind declared keys to exact existing hashes or absence.");
        if (assertions.Length > 100 || assertions.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != assertions.Length
            || assertions.Any(a => string.IsNullOrWhiteSpace(a.Id) || a.Id.Length > 100 || a.Phase is not ("Pre" or "Post") || a.Kind is not ("Scalar" or "ZeroRows")
                || !ParameterTypes.Contains(a.Type) || a.Operator is not ("Equal" or "NotEqual" or "Greater" or "Less") || a.TimeoutSeconds is < 1 or > 300
                || a.Sql is null || a.Sql.Length > 20000 || !ReadOnlySqlGuard.TryValidate(a.Sql, out _)))
            throw new InvalidOperationException("Release assertions must be unique, bounded read-only scalar or zero-row checks.");
        foreach(var assertion in assertions.Where(a=>a.Kind=="Scalar")) {
            try { ValidationGateService.ValidateExpected(assertion); }
            catch(Exception ex) when(ex is FormatException or OverflowException or InvalidOperationException) {
                throw new InvalidOperationException($"Assertion {assertion.Id} has an invalid {assertion.Type} expectation.");
            }
            if(assertion.Expected is null && assertion.Operator is "Greater" or "Less")throw new InvalidOperationException("NULL expectations support only Equal and NotEqual.");
        }
        // Preserve library context as well as the concrete execution selection:
        // the runner verifies hashes of migrations already applied on each DB.
        var document = new ReleaseDocument(1, all.Select(m => new ReleaseMigration(m, Hash(m.UpSql), Hash(m.DownSql), MigrationLinter.Analyze(m).ToArray(), MigrationLinter.AnalyzeScript(m.DownSql).ToArray())).ToArray(),
            parameters.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray(), dependencies.OrderBy(d => d.Version, StringComparer.Ordinal).ToArray(), assertions, request.SourceRevision,
            selected.Select(m => m.Version).ToArray(), prerequisites, schemaKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),request.ExpectedSchema?.OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray());
        var json = JsonSerializer.Serialize(document);
        if (json.Length > 10_000_000) throw new InvalidOperationException("The release exceeds the 10 MB artifact limit.");
        var release = new ReleaseBundle { WorkspaceId = db.ActiveWorkspace, Name = request.Name.Trim(), CreatedByUserId = db.ActorUserId,
            ParentReleaseId = request.ParentReleaseId, ContentJson = json, Sha256 = Hash(json) };
        db.ReleaseBundles.Add(release);
        return release;
    }

    public static ReleaseDocument Read(ReleaseBundle release, string? expectedHash = null)
    {
        if (Hash(release.ContentJson) != release.Sha256 || expectedHash is not null && expectedHash != release.Sha256)
            throw new InvalidOperationException("The immutable release hash does not match. Execution is blocked.");
        var document = JsonSerializer.Deserialize<ReleaseDocument>(release.ContentJson);
        if (document is null || document.FormatVersion != 1 || document.Migrations.Any(m => Hash(m.Migration.UpSql) != m.UpSha256 || Hash(m.Migration.DownSql) != m.DownSha256))
            throw new InvalidOperationException("The immutable release artifact is invalid.");
        return document;
    }

    internal static void ValidateParameters(ReleaseParameter[] parameters)
    {
        if(parameters.Length>100 || parameters.Any(p=>p is null || !Regex.IsMatch(p.Name,"^[A-Za-z_][A-Za-z0-9_]{0,127}$") || !ParameterTypes.Contains(p.Type) || p.Identifier && p.Type!="NVarChar")
            || parameters.Select(p=>p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=parameters.Length)
            throw new InvalidOperationException("Release parameter definitions must have unique SQL names and supported types. Identifiers use NVarChar.");
    }

    public static async Task<ReleaseBundle> GetAsync(AppDbContext db, Guid id) => await db.ReleaseBundles.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id)
        ?? throw new InvalidOperationException("The selected release is unavailable in this workspace.");

    public static async Task<Migration[]> MigrationsAsync(AppDbContext db, Deployment deployment)
    {
        if (deployment.ReleaseId is not { } id) throw new InvalidOperationException("This request predates immutable releases. Create a new request for review.");
        return Read(await GetAsync(db, id), deployment.ReleaseSha256 ?? throw new InvalidOperationException("The request has no reviewed release hash.")).Migrations.Select(m => m.Migration).ToArray();
    }
}
