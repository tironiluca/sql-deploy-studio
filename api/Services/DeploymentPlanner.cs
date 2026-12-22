using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record PlanDatabaseState(DatabaseIdentity Identity, PlanHistory[] History, PreflightFinding[]? Checks=null, SchemaPrecondition[]? Schema=null);
public sealed class DeploymentPlanner
{
    private readonly CryptoService crypto;
    private readonly Func<string, PreflightRequest, CancellationToken, Task<PlanDatabaseState>> read;
    public DeploymentPlanner(CryptoService crypto) { this.crypto=crypto;read=ReadStateAsync; }
    internal DeploymentPlanner(CryptoService crypto, Func<string, CancellationToken, Task<PlanDatabaseState>> read) { this.crypto = crypto; this.read = (connection,_,ct)=>read(connection,ct); }
    internal static string HistoryHash(IEnumerable<PlanHistory> history) => ReleaseService.Hash(JsonSerializer.Serialize(history));

    private static async Task<PlanDatabaseState> ReadStateAsync(string connectionString, PreflightRequest request, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(ct);
        var checks=await DeploymentPreflight.CheckAsync(connection,request.Mode,request.Prerequisites,ct);
        var identity = await TargetMigrationJournal.IdentityAsync(connection, ct);
        var configured=new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if(configured.Length>0 && !configured.Equals(identity.Database,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("The connected database differs from the configured catalog.");
        var exists = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.__schema_migrations','U') IS NULL THEN 0 ELSE 1 END", commandTimeout:30, cancellationToken:ct));
        var history = exists == 0 ? [] : (await connection.QueryAsync<(string Version, byte[] Hash)>(new CommandDefinition("SELECT version,hash FROM dbo.__schema_migrations ORDER BY applied_at,version", commandTimeout:30, cancellationToken:ct)))
            .Select(row => new PlanHistory(row.Version, Convert.ToHexString(row.Hash))).ToArray();
        return new(identity, history,checks,await DeploymentPreflight.CaptureScopeAsync(connection,request.SchemaKeys,ct));
    }

    internal static string TargetEngine(IEnumerable<Target> targets)
    {
        var engines = targets.Select(t => t.Engine).Distinct().ToList();
        if (engines.Count != 1 || !DatabaseEngines.IsSupported(engines[0]))
            throw new InvalidOperationException("Select connections for a single database engine per deployment.");
        return engines[0];
    }

    internal static string RenderSql(string engine, string sql, IReadOnlyDictionary<string,string> identifiers) =>
        engine == DatabaseEngines.SqlServer ? TypedSqlParameters.RenderIdentifiers(sql,identifiers)
            : NativeSql.RenderIdentifiers(engine,sql,identifiers);

    internal static Migration[] RenderMigrations(IEnumerable<Migration> migrations, IEnumerable<Target> targets, PlanDocument plan)
    {
        var engine = TargetEngine(targets);
        return migrations.Select(m => m with
        {
            UpSql = RenderSql(engine,m.UpSql,plan.Identifiers),
            DownSql = RenderSql(engine,m.DownSql,plan.Identifiers)
        }).ToArray();
    }

    public async Task<DeploymentPlan> FreezeAsync(AppDbContext db, ReleaseBundle release, CreatePlanRequest request, ProfileBinding[] bindings, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(request.Mode) || request.TargetIds is not {Length:>0 and <=100} || request.ReleaseId!=release.Id) throw new InvalidOperationException("Select a supported mode, release and at most 100 targets.");
        var document = ReleaseService.Read(release);
        var (values, identifiers) = TypedSqlParameters.Bind(document.Parameters, request.Parameters);
        var targets = await db.Targets.Where(t => request.TargetIds.Contains(t.Id)).ToListAsync(ct);
        if (targets.Count != request.TargetIds.Distinct().Count() || targets.Count == 0) throw new InvalidOperationException("Select available connections for this plan.");
        var engine = TargetEngine(targets);
        var assertions=document.Assertions.Select(a=>a with {Sql=RenderSql(engine,a.Sql,identifiers)}).ToArray();
        // Releases frozen by an earlier version can hold an expectation that is no longer accepted.
        // Refuse it here, not in a check that runs after the migration.
        foreach (var assertion in assertions.Where(a => a.Kind == "Scalar"))
            try { ValidationGateService.ValidateExpected(assertion); }
            catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException) { throw new InvalidOperationException($"Assertion {assertion.Id} has an invalid {assertion.Type} expectation. Freeze the release again with a corrected one."); }
        if (engine != DatabaseEngines.SqlServer && assertions.Any(a => !NativeSql.IsSelect(a.Sql)))
            throw new InvalidOperationException("Native validation gates require a single supported read-only SELECT.");
        if(request.Rollout is {} rollout)ProgressiveRollouts.Validate(rollout,request.TargetIds,request.Mode,assertions);
        var versions = document.SelectedVersions ?? document.Migrations.Select(m => m.Migration.Version).ToArray();
        var migrations = document.Migrations.Select(m => m.Migration with {
            UpSql = RenderSql(engine,m.Migration.UpSql, identifiers), DownSql = RenderSql(engine,m.Migration.DownSql, identifiers)
        }).ToArray();
        var planned = new List<PlanTarget>();
        foreach (var target in targets.OrderBy(t => t.Id)) {
            var binding = bindings.SingleOrDefault(b => b.TargetId == target.Id);
            var connection = await db.EngineConnectionAsync(target, crypto, request.Mode == DeployMode.DryRunCompile ? "Read" : "Write", true, binding?.ProfileId, ct);
            PlanDatabaseState state;
            var preflight = new PreflightRequest(request.Mode,document.Prerequisites ?? [],document.SchemaPreconditionKeys ?? []);
            try { state = engine == DatabaseEngines.SqlServer ? await read(connection,preflight,ct)
                : await NativeMigrations.InspectAsync(engine,connection,ct,preflight); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (engine != DatabaseEngines.SqlServer && ex is not InvalidOperationException)
            { throw new InvalidOperationException("Native plan capture failed. Check database access, prerequisites and history."); }
            catch (Exception ex) { throw new InvalidOperationException("Plan capture failed: " + ErrorRedactor.Sanitize(ex.Message, [connection])); }
            if(request.Mode!=DeployMode.Rollback && document.ExpectedSchema is {} expected){
                try{DeploymentPreflight.ValidateScope(expected,state.Schema ?? []);}catch(InvalidOperationException){throw new InvalidOperationException("Live schema differs from the release's frozen expectation. Check it again and freeze a newly reviewed release.");}
            }
            try { MigrationRunner.ValidateIntegrity(migrations,state.History.ToDictionary(h=>h.Version,h=>Convert.FromHexString(h.Hash)),allowMissing:request.Mode!=DeployMode.Rollback); }
            catch(InvalidOperationException ex) { throw new InvalidOperationException($"Target {target.Name}: {ex.Message}",ex); }
            var direction = request.Mode == DeployMode.Rollback ? "Down" : "Up";
            if (direction == "Down" && string.IsNullOrWhiteSpace(request.ToVersion)) throw new InvalidOperationException("Rollback plans require a kept version.");
            var steps = direction == "Down" ? MigrationRunner.PlanRollback(migrations, state.History.Where(h => string.CompareOrdinal(h.Version, request.ToVersion) > 0).Select(h => h.Version).ToArray())
                : migrations.Where(m => versions.Contains(m.Version) && !state.History.Any(h => h.Version == m.Version)).ToArray();
            var dryRun = request.Mode == DeployMode.DryRunTransaction ? DryRunMode.TransactionSimulated : request.Mode == DeployMode.DryRunCompile ? DryRunMode.CompileOnly : DryRunMode.None;
            foreach (var migration in steps)
            {
                if (engine == DatabaseEngines.SqlServer) MigrationTransactionPolicy.Validate(migration, direction, dryRun);
                else NativeMigrations.ValidateScript(engine,migration,direction,dryRun);
            }
            planned.Add(new(target.Id, state.Identity, state.History, HistoryHash(state.History), steps.Select(m => new PlanStep(m.Version, direction,
                ReleaseService.Hash(direction == "Up" ? m.UpSql : m.DownSql), engine != DatabaseEngines.SqlServer ? MigrationLinter.AnalyzeNativeDirection(m,engine,direction).ToArray() : direction == "Up" ? document.Migrations.Single(f => f.Migration.Version == m.Version).Findings : document.Migrations.Single(f => f.Migration.Version == m.Version).DownFindings ?? [])).ToArray(),
                [..state.Checks ?? [],new PreflightFinding("RollbackAvailability",steps.All(m=>!string.IsNullOrWhiteSpace(m.DownSql)),steps.All(m=>!string.IsNullOrWhiteSpace(m.DownSql))?"Down scripts are available for every planned step.":"Missing Down scripts: "+string.Join(", ",steps.Where(m=>string.IsNullOrWhiteSpace(m.DownSql)).Select(m=>m.Version)),request.Mode==DeployMode.Rollback)],
                state.Schema ?? [],document.Prerequisites ?? [],request.Mode,EnvironmentPolicies.EnvironmentKey(target.Environment)));
        }
        var policies=await EnvironmentPolicies.CaptureAsync(db,targets,release.Id,DateTimeOffset.UtcNow,ct);
        foreach(var policy in policies)EnvironmentPolicies.CheckDefinitions([policy],assertions,planned.Where(p=>targets.Any(t=>t.Id==p.TargetId && EnvironmentPolicies.EnvironmentKey(t.Environment)==policy.Environment)).ToArray(),request.Mode);
        var planDocument = new PlanDocument(1, release.Id, release.Sha256, request.Mode, request.ToVersion, versions,
            bindings.OrderBy(b => b.TargetId).ToArray(), planned.ToArray(), values, identifiers, EnvironmentPolicies.Version(policies),assertions,policies,request.Rollout);
        var json = JsonSerializer.Serialize(planDocument);
        var plan = new DeploymentPlan { WorkspaceId = db.ActiveWorkspace, CreatedByUserId = db.ActorUserId, ReleaseId = release.Id, ContentJson = json, Sha256 = ReleaseService.Hash(json) };
        db.DeploymentPlans.Add(plan); return plan;
    }

    public static PlanDocument Read(DeploymentPlan plan, string? expectedHash = null)
    {
        if (ReleaseService.Hash(plan.ContentJson) != plan.Sha256 || expectedHash is not null && expectedHash != plan.Sha256) throw new InvalidOperationException("The immutable plan hash changed. Replan before execution.");
        return JsonSerializer.Deserialize<PlanDocument>(plan.ContentJson) is { FormatVersion:1 } document ? document : throw new InvalidOperationException("Unsupported plan format.");
    }
    public static async Task<DeploymentPlan> GetAsync(AppDbContext db, Guid id) => await db.DeploymentPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id)
        ?? throw new InvalidOperationException("The selected plan is unavailable in this workspace.");
    public static PlanDocument ValidateBinding(DeploymentPlan plan, Deployment deployment)
    {
        var document = Read(plan, deployment.PlanSha256 ?? throw new InvalidOperationException("The reviewed plan hash is missing."));
        var bindings = JsonSerializer.Deserialize<ProfileBinding[]>(deployment.ProfileBindingsJson) ?? [];
        if (plan.Id != deployment.PlanId || document.ReleaseId != deployment.ReleaseId || document.ReleaseSha256 != deployment.ReleaseSha256 || document.Mode != deployment.Mode || document.ToVersion != deployment.ToVersion
            || !document.Versions.SequenceEqual(deployment.Versions) || !document.Targets.Select(t => t.TargetId).Order().SequenceEqual(deployment.TargetIds.Distinct().Order())
            || !document.Profiles.Select(p => (p.TargetId,p.ProfileId,p.Revision,p.TargetRevision)).OrderBy(p => p.TargetId)
                .SequenceEqual(bindings.Select(p => (p.TargetId,p.ProfileId,p.Revision,p.TargetRevision)).OrderBy(p => p.TargetId)))
            throw new InvalidOperationException("Reviewed inputs changed. Create a new plan and approval.");
        ProgressiveRollouts.ValidateBinding(document,deployment);
        return document;
    }
    internal static async Task ValidateStateAsync(Microsoft.Data.SqlClient.SqlConnection connection, Dictionary<string, byte[]> history, PlanTarget? plan, CancellationToken ct)
    {
        if (plan is null) return;
        var identity = await TargetMigrationJournal.IdentityAsync(connection, ct);
        await DeploymentPreflight.CheckAsync(connection,plan.Mode,plan.Prerequisites ?? [],ct);
        DeploymentPreflight.ValidateScope(plan.SchemaPreconditions ?? [],await DeploymentPreflight.CaptureScopeAsync(connection,(plan.SchemaPreconditions ?? []).Select(p=>p.Key).ToArray(),ct));
        ValidateState(plan, identity, history.Select(pair => new PlanHistory(pair.Key, Convert.ToHexString(pair.Value))));
    }
    internal static void ValidateState(PlanTarget plan, DatabaseIdentity identity, IEnumerable<PlanHistory> history)
    {
        if (identity != plan.Identity || HistoryHash(history) != plan.HistorySha256)
            throw new InvalidOperationException("The database identity or migration history changed after planning. Create a new plan and approval.");
    }
}
