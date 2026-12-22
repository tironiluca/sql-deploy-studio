using Microsoft.AspNetCore.Authentication;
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
using var dataLock = StandaloneHost.Enabled ? StandaloneHost.LockDataDirectory() : null;
var builder = StandaloneHost.Enabled ? StandaloneHost.CreateBuilder(args) : WebApplication.CreateBuilder(args);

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
var appDbConnectionString = StandaloneHost.Enabled
    ? new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(StandaloneHost.DataDirectory, "data", "app.db") }.ToString()
    : builder.Configuration.GetConnectionString("AppDb") ?? "Data Source=app.db";
var appDbBuilder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(appDbConnectionString);
var appDbDir = Path.GetDirectoryName(appDbBuilder.DataSource);
if (!string.IsNullOrEmpty(appDbDir)) Directory.CreateDirectory(appDbDir);
builder.Services.AddDbContextFactory<AppDbContext>(opt => opt.UseSqlite(appDbConnectionString));
builder.Services.AddScoped<WorkspaceAccess>();
var browser = StandaloneHost.Enabled ? null : BrowserSignIn.Read(builder.Configuration);
if (StandaloneHost.Enabled)
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Standalone SQL Deploy Studio requires Windows.");
    builder.Services.AddSingleton(StandaloneHost.OpenKey(appDbBuilder.DataSource));
    builder.Services.AddSingleton<IWindowsGroupDirectory, DisabledGroupDirectory>();
}
else
{
    builder.Services.AddSingleton<CryptoService>();
    if (browser is null) builder.Services.AddSingleton<IWindowsGroupDirectory, WindowsGroupDirectory>();
    else builder.Services.AddSingleton<IWindowsGroupDirectory, DisabledGroupDirectory>();
}
builder.Services.AddScoped<LegacyWorkspaceService>();
builder.Services.AddScoped(sp => {
    var db = sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
    sp.GetRequiredService<WorkspaceAccess>().Apply(db);
    return db;
});

// Core services
builder.Services.AddSignalR();
builder.Services.AddSingleton<ConnectedLogUsers>();
builder.Services.AddSingleton<WorkClaims>();
builder.Services.AddSingleton<SqlExecutor>();
builder.Services.AddSingleton<DatabaseExplorerService>();
builder.Services.AddSingleton<SchemaCompareService>();
builder.Services.AddSingleton<DatabaseCloneService>();
builder.Services.AddSingleton<MigrationParser>();
builder.Services.AddSingleton<DeploymentPlanner>();
builder.Services.AddSingleton<MigrationRunner>();
builder.Services.AddSingleton<DeploymentService>();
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
builder.Services.AddHttpClient(GitReleaseService.HttpClientName,client=>client.Timeout=TimeSpan.FromSeconds(60))
    .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler{AllowAutoRedirect=false});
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

var interactiveScheme = StandaloneHost.Enabled ? StandaloneSession.Scheme : browser is null ? NegotiateDefaults.AuthenticationScheme : BrowserSignIn.Scheme;
var authentication = builder.Services.AddAuthentication("Application")
    .AddPolicyScheme("Application", "Interactive or scoped automation", options =>
        options.ForwardDefaultSelector = context => HasBearerToken(context) ? AutomationAccess.Scheme : interactiveScheme)
    .AddScheme<AuthenticationSchemeOptions, AutomationAuthenticationHandler>(AutomationAccess.Scheme, _ => { });
if (StandaloneHost.Enabled)
{
    builder.Services.AddSingleton<StandaloneSession>();
    authentication.AddScheme<AuthenticationSchemeOptions, StandaloneAuthenticationHandler>(StandaloneSession.Scheme, _ => { });
    builder.Services.AddAuthorization(options =>
    {
        var owner = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(context =>
            StandaloneSession.IsOwner(context.User)).Build();
        options.AddPolicy("CanAdminister", owner);
        options.AddPolicy("ApplicationAccess", owner);
        options.AddPolicy("CanApprove", owner);
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    });
}
else if (browser is not null)
{
    browser.Register(authentication);
}
else
{
    authentication.AddNegotiate();
    var requiredGroup = builder.Configuration["Authorization:RequiredGroup"];
    if (string.IsNullOrWhiteSpace(requiredGroup))
        throw new InvalidOperationException("Authorization:RequiredGroup must be set - see docs/security.md.");
    var administratorGroup = builder.Configuration["Authorization:AdministratorGroup"];
    if (string.IsNullOrWhiteSpace(administratorGroup))
        throw new InvalidOperationException("Authorization:AdministratorGroup must be configured for legacy resource administration.");
    var approverGroup = builder.Configuration["Authorization:ApproverGroup"];
    if (string.IsNullOrWhiteSpace(approverGroup)) approverGroup = requiredGroup;

    builder.Services.AddSingleton<IAuthorizationHandler, WindowsGroupHandler>();
    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("CanAdminister", policy => policy.RequireAuthenticatedUser().AddRequirements(new WindowsGroupRequirement(administratorGroup)));
        options.AddPolicy("ApplicationAccess", policy => policy.RequireAuthenticatedUser().AddRequirements(new WindowsGroupRequirement(requiredGroup)));
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireAssertion(context => context.User.Identity?.AuthenticationType == AutomationAccess.Scheme || WindowsGroupHandler.IsMember(context.User, requiredGroup))
            .Build();
        options.AddPolicy("CanApprove", policy => policy.RequireAuthenticatedUser().AddRequirements(new WindowsGroupRequirement(approverGroup)));
    });
}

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

if (browser is not null) app.Use(browser.RequireHttps);
if (browser is null && !StandaloneHost.Enabled && app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseSerilogRequestLogging();
app.Use(async(context,next)=>{context.Response.Headers["X-SqlDeploy-Correlation"]=System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");await next();});
app.UseResponseCompression();
if (StandaloneHost.Enabled)
{
    app.Use(StandaloneHost.RequireLocalRequest);
    app.UseDefaultFiles();
    app.UseStaticFiles();
}
app.UseRouting();
app.UseAuthentication();
app.Use(async(context,next)=>{if(HasBearerToken(context) && context.User.Identity?.AuthenticationType!=AutomationAccess.Scheme){context.Response.StatusCode=401;return;}await next();});
if (browser is not null) app.Use(browser.BrowserRequests);
app.UseAuthorization();
app.UseMiddleware<WorkspaceMiddleware>();

// Serves the built web UI (web/dist copied into wwwroot) when hosted as a
// single IIS site - see docs/iis-hosting.md. No-op under Docker Compose,
// which keeps serving the web UI from its own nginx container instead;
// wwwroot is empty there. Placed after UseAuthorization (not the more
// common placement before UseRouting) specifically so the FallbackPolicy
// still gates these static requests too, since there's no matching
// controller/hub endpoint for them to attach authorization metadata to.
if (!StandaloneHost.Enabled)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.MapControllers();
app.MapHub<LogsHub>("/hubs/logs", options => options.CloseOnAuthenticationExpiration = browser is not null);
if (StandaloneHost.Enabled)
{
    await using var standaloneApp = app;
    await app.StartAsync();
    StandaloneHost.OpenBrowser(app);
    await app.WaitForShutdownAsync();
}
else
{
    await app.RunAsync();
}

static bool HasBearerToken(HttpContext context) =>
    context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
