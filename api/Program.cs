using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Hubs;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

if(args.FirstOrDefault()=="maintenance"){Environment.ExitCode=MaintenanceCli.Run(args.Skip(1).ToArray());return;}
var builder = WebApplication.CreateBuilder(args);

// Serilog. Sinks (Console + rolling File) come entirely from appsettings.json's
// Serilog:WriteTo section via ReadFrom.Configuration - they used to also be
// added here in code, registering both sinks twice over and duplicating every
// log line. The file path there is relative to the content root (like
// ConnectionStrings:AppDb), so it resolves under the site root on IIS/Windows
// too, not just the /app WORKDIR this used to assume inside the Linux container.
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .CreateLogger();
builder.Host.UseSerilog();

// EF Core (SQLite) for audit/targets. Registered as a factory (for
// singleton/background code - the deployment worker and its durable
// execution history - to create its own short-lived context per
// unit of work) plus a scoped AppDbContext built from that same factory for
// ordinary per-request controller injection. This is the officially
// documented way to get both: calling AddDbContext *and* AddDbContextFactory
// separately registers two conflicting DbContextOptions<AppDbContext> - a
// singleton (the factory) ends up depending on a scoped one - which fails
// ASP.NET Core's service-provider validation (only enforced in Development,
// which is exactly why this stayed hidden until tested with
// ASPNETCORE_ENVIRONMENT=Development).
var appDbConnectionString = builder.Configuration.GetConnectionString("AppDb") ?? "Data Source=app.db";
var appDbBuilder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(appDbConnectionString);
var appDbDir = Path.GetDirectoryName(appDbBuilder.DataSource);
if (!string.IsNullOrEmpty(appDbDir)) Directory.CreateDirectory(appDbDir);
builder.Services.AddDbContextFactory<AppDbContext>(opt => opt.UseSqlite(appDbConnectionString));
builder.Services.AddScoped<WorkspaceAccess>();
builder.Services.AddSingleton<IWindowsGroupDirectory,WindowsGroupDirectory>();
builder.Services.AddScoped<LegacyWorkspaceService>();
builder.Services.AddScoped(sp => {
    var db = sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
    sp.GetRequiredService<WorkspaceAccess>().Apply(db);
    return db;
});

// Core services
builder.Services.AddSignalR();
builder.Services.AddSingleton<ConnectedLogUsers>();
builder.Services.AddSingleton<SqlExecutor>();
builder.Services.AddSingleton<DatabaseExplorerService>();
builder.Services.AddSingleton<SchemaCompareService>();
builder.Services.AddSingleton<DatabaseCloneService>();
builder.Services.AddSingleton<MigrationParser>();
builder.Services.AddSingleton<DeploymentPlanner>();
builder.Services.AddSingleton<MigrationRunner>();
builder.Services.AddSingleton<DeploymentService>();
builder.Services.AddSingleton<CryptoService>();
builder.Services.AddSingleton<DeploymentWorkStore>();
builder.Services.AddSingleton<DeploymentStepJournal>();
builder.Services.AddSingleton<DeploymentWorkSignal>();
builder.Services.AddHostedService<DeploymentWorker>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton<INotificationService>(sp=>sp.GetRequiredService<NotificationService>());
builder.Services.AddHostedService<LegacyNotificationWorker>();
builder.Services.AddHttpClient("scoped-notifications",client=>client.Timeout=TimeSpan.FromSeconds(20))
    .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler{AllowAutoRedirect=false,UseDefaultCredentials=false});
builder.Services.AddSingleton<IScopedNotificationTransport,ScopedNotificationTransport>();
builder.Services.AddHostedService<NotificationDeliveryWorker>();
builder.Services.AddSingleton<MigrationStatusService>();
builder.Services.AddSingleton<SchemaDriftService>();
builder.Services.AddSingleton<MigrationVerifyService>();
builder.Services.AddHostedService<DeploymentSchedulerWorker>();
builder.Services.AddSingleton<SchemaPollingWorker>();
builder.Services.AddHostedService<CloneJobWorker>();
builder.Services.AddSingleton<DriftCapture>();
builder.Services.AddSingleton<ImpactCapture>();
builder.Services.AddSingleton<OperationsTelemetry>();
builder.Services.AddSingleton<ManagedBackupService>();
builder.Services.AddHostedService<OperationsTelemetryWorker>();
builder.Services.AddHostedService<SchemaPollingWorker>(sp => sp.GetRequiredService<SchemaPollingWorker>());

builder.Services.AddScoped<WorkspaceAuthorizationFilter>();
builder.Services.AddControllers(options => options.Filters.AddService<WorkspaceAuthorizationFilter>())
    .AddJsonOptions(options =>
    {
        // Without this, enums (DeployMode) only deserialize from their numeric
        // value, so the web UI's `{"mode":"Apply"}` requests fail with a 400 -
        // every deployment request from the UI was broken until this was added.
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Schema comparison responses can contain several megabytes of repetitive SQL
// and JSON. Negotiate Brotli (where supported) or Gzip with the client so that
// transfer size is substantially lower without changing the API contract.
// HTTPS is enabled explicitly because the site is normally served through IIS
// over TLS; these responses contain schemas, not credentials or other secrets.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});

// Windows Integrated Auth: this tool runs arbitrary SQL against every
// registered target, so every endpoint requires an authenticated Windows
// identity by default (FallbackPolicy) rather than opting in per-controller.
// On Linux (this API's Docker image) Negotiate authenticates via NTLM out of
// the box; real Kerberos SSO additionally needs the container joined to the
// domain (or a keytab) - see docs/security.md.
builder.Services.AddAuthentication(options=>{options.DefaultScheme="Application";options.DefaultChallengeScheme="Application";})
    .AddPolicyScheme("Application","Windows or scoped automation",options=>options.ForwardDefaultSelector=context=>context.Request.Headers.Authorization.ToString().StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)?AutomationAccess.Scheme:NegotiateDefaults.AuthenticationScheme)
    .AddNegotiate().AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions,AutomationAuthenticationHandler>(AutomationAccess.Scheme,_=>{});

// Access is further restricted to a single AD group (Authorization:RequiredGroup)
// rather than "any authenticated Windows user" - see WindowsGroupRequirement
// for why this can't just be AuthorizationPolicyBuilder.RequireRole(), and
// docs/security.md for why this only works when hosted on IIS/Windows.
var requiredGroup = builder.Configuration["Authorization:RequiredGroup"];
if (string.IsNullOrWhiteSpace(requiredGroup))
{
    throw new InvalidOperationException(
        "Authorization:RequiredGroup must be set - see docs/security.md.");
}
// Approving/rejecting a pending deployment is further restricted to its own
// AD group (Authorization:ApproverGroup) rather than "anyone in
// RequiredGroup", so the two can be split later (e.g. a broader group that
// can view/request vs. a narrower one that can approve Prod). It falls back
// to RequiredGroup when no separate approver group is
// configured.
// The named CanApprove policy intentionally checks the approver group itself.
// It is the authority for the approve/reject operation; this also makes a
// dedicated approver group usable without relying on how the fallback policy
// is composed by a particular host.
var approverGroup = builder.Configuration["Authorization:ApproverGroup"];
var administratorGroup = builder.Configuration["Authorization:AdministratorGroup"];
if (string.IsNullOrWhiteSpace(administratorGroup)) throw new InvalidOperationException("Authorization:AdministratorGroup must be configured for legacy resource administration.");
if (string.IsNullOrWhiteSpace(approverGroup)) approverGroup = requiredGroup;
builder.Services.AddSingleton<IAuthorizationHandler, WindowsGroupHandler>();
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CanAdminister", policy => policy.RequireAuthenticatedUser().AddRequirements(new WindowsGroupRequirement(administratorGroup)));
    options.AddPolicy("ApplicationAccess", policy => policy.RequireAuthenticatedUser().AddRequirements(new WindowsGroupRequirement(requiredGroup)));
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireAssertion(context=>context.User.Identity?.AuthenticationType==AutomationAccess.Scheme || WindowsGroupHandler.IsMember(context.User,requiredGroup))
        .Build();
    options.AddPolicy("CanApprove", policy => policy
        .RequireAuthenticatedUser()
        .AddRequirements(new WindowsGroupRequirement(approverGroup)));
});

var app = builder.Build();

// CryptoService is registered as a singleton but nothing resolves it eagerly
// on its own, so if SQLDEPLOY_ENCRYPTION_KEY is missing it would otherwise
// only throw the first time something actually tries to encrypt/decrypt a
// target - i.e. well after the container looks "up". Force construction now
// so a missing/invalid key crashes startup immediately instead of silently
// looking healthy until the first deployment attempt.
app.Services.GetRequiredService<CryptoService>();

// Apply pending EF Core migrations (baselining an already-deployed database
// with no migration history yet - see DatabaseInitializer for why this isn't
// just Database.MigrateAsync()).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
    await DatabaseInitializer.EnsureMigratedAsync(db);
    if(await db.RecoveryHolds.AnyAsync(h=>h.ReviewedAtUtc==null))throw new InvalidOperationException("Restored metadata is held for recovery review. Reconcile accounts, grants and database receipts offline, then record the completed review with maintenance release-hold before starting this host.");
    await WorkspaceBootstrap.MigrateSecretsAsync(db);
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseSerilogRequestLogging();
app.Use(async(context,next)=>{context.Response.Headers["X-SqlDeploy-Correlation"]=System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");await next();});
app.UseResponseCompression();
app.UseRouting();
app.UseAuthentication();
app.Use(async(context,next)=>{if(context.Request.Headers.Authorization.ToString().StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase) && context.User.Identity?.AuthenticationType!=AutomationAccess.Scheme){context.Response.StatusCode=401;return;}await next();});
app.UseAuthorization();
app.UseMiddleware<WorkspaceMiddleware>();

// Serves the built web UI (web/dist copied into wwwroot) when hosted as a
// single IIS site - see docs/iis-hosting.md. No-op under Docker Compose,
// which keeps serving the web UI from its own nginx container instead;
// wwwroot is empty there. Placed after UseAuthorization (not the more
// common placement before UseRouting) specifically so the FallbackPolicy
// still gates these static requests too, since there's no matching
// controller/hub endpoint for them to attach authorization metadata to.
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.MapHub<LogsHub>("/hubs/logs");
app.Run();
