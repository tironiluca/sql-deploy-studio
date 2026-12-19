using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController]
[Route("api/schema-polling/tasks")]
[Authorize(Policy = "CanApprove")]
public sealed class SchemaPollingController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly SchemaPollingWorker _worker;
    private readonly IConfiguration _configuration;
    public SchemaPollingController(AppDbContext db, CryptoService crypto, SchemaPollingWorker worker, IConfiguration configuration) { _db = db; _crypto = crypto; _worker = worker; _configuration = configuration; }

    // Every endpoint requires an authenticated Windows identity (see the
    // FallbackPolicy in Program.cs), so User.Identity.Name is always
    // populated here; the fallback is just defensive.
    private string CurrentUser => User?.Identity?.Name ?? "api";

    [HttpGet]
    public async Task<IActionResult> List() => Ok((await _db.SchemaPollingTasks.OrderBy(t => t.CreatedAtUtc).ToListAsync()).Select(ToView));

    [HttpGet("queue")]
    public async Task<ActionResult<SchemaPollingQueueItem[]>> Queue(CancellationToken ct)
    {
        var runs = await (from run in _db.SchemaPollingRuns.AsNoTracking()
                          join task in _db.SchemaPollingTasks.AsNoTracking() on run.TaskId equals task.Id
                          join target in _db.Targets.AsNoTracking() on task.TargetId equals target.Id
                          where SchemaPollingWorker.ActiveStatuses.Contains(run.Status)
                          orderby (run.Status == "Capturing" && run.CaptureAttemptCount > 0 || run.Status == "Publishing" || run.Status == "Pushing") descending, run.StartedAtUtc, run.Id
                          select new { run.Id, run.TaskId, task.Alias, ConnectionName = target.Name, task.Branch, target.Environment,
                              run.SourceEnvironment, run.Status, run.StartedAtUtc, run.RetryAtUtc, run.CaptureAttemptCount, run.AttemptCount, run.Error })
            .ToArrayAsync(ct);
        var allowed = new HashSet<string?>();
        foreach (var environment in runs.Select(run => run.SourceEnvironment).Concat(runs.Select(run => run.Environment)).Distinct())
            if (await EnvironmentVisibility.EnvironmentAsync(_db, environment, WorkspacePermission.Query, ct)) allowed.Add(environment);

        return Ok(runs.Where(run => allowed.Contains(run.Environment) && allowed.Contains(run.SourceEnvironment))
            .Select(run => new SchemaPollingQueueItem(run.Id, run.TaskId, string.IsNullOrWhiteSpace(run.Alias) ? run.ConnectionName : run.Alias, run.ConnectionName,
                run.Branch, run.Status, DateTime.SpecifyKind(run.StartedAtUtc, DateTimeKind.Utc),
                run.RetryAtUtc is { } retry ? DateTime.SpecifyKind(retry, DateTimeKind.Utc) : null,
                run.CaptureAttemptCount, run.AttemptCount, run.Error is null ? null : ErrorRedactor.Sanitize(run.Error))).ToArray());
    }

    // New-task branch lookup accepts a fresh PAT or a saved repository selection.
    [HttpPost("discover-branches")]
    public async Task<IActionResult> DiscoverBranches([FromBody] DiscoverSchemaPollingBranchesDto dto)
    {
        try
        {
            var repository = await ResolveRepository(dto.RepositoryUrl, dto.PersonalAccessToken, dto.CredentialSourceTaskId, dto.RepositoryCredentialId);
            var branches = await new SchemaGitRemoteBrowser(_configuration).DiscoverBranchesAsync(repository.Url, repository.Token, HttpContext.RequestAborted);
            return Ok(new SchemaPollingBranchesView(branches.ToArray()));
        }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
    }

    // Same lookup as above, but for an existing task's edit form: reuses the
    // task's stored, encrypted token instead of requiring the caller to
    // re-enter a PAT it already saved.
    [HttpPost("{id:guid}/discover-branches")]
    public async Task<IActionResult> DiscoverBranchesForTask(Guid id, [FromBody] DiscoverSchemaPollingBranchesForTaskDto dto)
    {
        var task = await _db.SchemaPollingTasks.FindAsync(id);
        if (task is null) return NotFound();
        var repositoryUrl = string.IsNullOrWhiteSpace(dto.RepositoryUrl) ? task.RepositoryUrl : dto.RepositoryUrl.Trim();
        try
        {
            if (new Uri(GitRepositoryValidation.NormalizeHttpsUrl(repositoryUrl)).AbsoluteUri != new Uri(task.RepositoryUrl).AbsoluteUri)
                return BadRequest(new { message = "Enter a new credential to use a different repository URL." });
            var branches = await new SchemaGitRemoteBrowser(_configuration).DiscoverBranchesAsync(repositoryUrl, await _db.RepositoryTokenAsync(task, _crypto), HttpContext.RequestAborted);
            return Ok(new SchemaPollingBranchesView(branches.ToArray()));
        }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateSchemaPollingTaskDto dto)
    {
        if (dto.PollIntervalMinutes < 15) return BadRequest(new { message = "PollIntervalMinutes must be at least 15." });
        if (string.IsNullOrWhiteSpace(dto.Branch)) return BadRequest(new { message = "Branch is required." });
        if (!ValidAlias(dto.Alias)) return BadRequest(new { message = "Alias must be 1 to 48 letters, digits, hyphens, or underscores, starting with a letter or digit." });
        (string Url, string Token, Guid? ProfileId) repository;
        try { repository = await ResolveRepository(dto.RepositoryUrl, dto.PersonalAccessToken, dto.CredentialSourceTaskId, dto.RepositoryCredentialId); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
        var target = await _db.Targets.SingleOrDefaultAsync(t => t.Id == dto.TargetId);
        if (target is null) return BadRequest(new { message = "Choose an available registered target." });
        var now = DateTime.UtcNow;
        SchemaPollingOptions options;
        try { options = OptionsFor(target.Engine, (dto.Options ?? new()).Validate()); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
        var task = new SchemaPollingTask {
            ActorUserId = _db.ActorUserId,
            TargetId = dto.TargetId, PollIntervalMinutes = dto.PollIntervalMinutes, RepositoryUrl = repository.Url, Branch = dto.Branch.Trim(),
            EncryptedToken = _crypto.Encrypt(repository.Token), CreatedBy = CurrentUser, Alias = dto.Alias!.Trim(), Enabled = dto.Enabled,
            NextDueAtUtc = now, CreatedAtUtc = now, UpdatedAtUtc = now, OptionsJson = System.Text.Json.JsonSerializer.Serialize(options)
        };
        if (_db.ActiveWorkspace is not null) {
            var credentialId = repository.ProfileId;
            if (credentialId is null) {
                var credential = new RepositoryCredential { OwnerUserId = _db.ActorUserId, RepositoryUrl = repository.Url,
                    EncryptedSecret = _crypto.Encrypt(repository.Token), AllowBackgroundUse = true };
                _db.RepositoryCredentials.Add(credential); credentialId = credential.Id;
            }
            task.RepositoryCredentialId = credentialId; task.EncryptedToken = "";
            try { task.ProfileBindingsJson = System.Text.Json.JsonSerializer.Serialize(await _db.BindProfilesAsync([dto.TargetId], false, dto.ProfileId.HasValue ? new Dictionary<Guid, Guid>{{dto.TargetId,dto.ProfileId.Value}} : null, allowNative:true)); }
            catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
        }
        _db.SchemaPollingTasks.Add(task); await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), new { id = task.Id }, ToView(task));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        var task = await _db.SchemaPollingTasks.FindAsync(id);
        return task is null ? NotFound() : Ok(ToView(task));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateSchemaPollingTaskDto dto)
    {
        var task = await _db.SchemaPollingTasks.FindAsync(id);
        if (task is null) return NotFound();
        if (dto.PollIntervalMinutes < 15) return BadRequest(new { message = "PollIntervalMinutes must be at least 15." });
        if (string.IsNullOrWhiteSpace(dto.RepositoryUrl) || string.IsNullOrWhiteSpace(dto.Branch)) return BadRequest(new { message = "RepositoryUrl and Branch are required." });
        if (!ValidAlias(dto.Alias)) return BadRequest(new { message = "Alias must be 1 to 48 letters, digits, hyphens, or underscores, starting with a letter or digit." });
        string repositoryUrl;
        try { repositoryUrl = GitRepositoryValidation.NormalizeHttpsUrl(dto.RepositoryUrl.Trim()); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
        SchemaPollingOptions options;
        try {
            var target = await _db.Targets.SingleOrDefaultAsync(t => t.Id == task.TargetId);
            if (target is null) return NotFound();
            options = OptionsFor(target.Engine, dto.Options?.Validate() ?? SchemaPollingOptions.Read(task.OptionsJson));
        }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
        task.OptionsJson = System.Text.Json.JsonSerializer.Serialize(options);
        task.PollIntervalMinutes = dto.PollIntervalMinutes; task.RepositoryUrl = repositoryUrl; task.Branch = dto.Branch.Trim(); task.Alias = dto.Alias!.Trim(); task.Enabled = dto.Enabled; task.UpdatedAtUtc = DateTime.UtcNow;
        if (_db.ActiveWorkspace is null) {
            if (!string.IsNullOrWhiteSpace(dto.PersonalAccessToken)) task.EncryptedToken = _crypto.Encrypt(dto.PersonalAccessToken);
        } else {
            task.ActorUserId = _db.ActorUserId;
            try { task.ProfileBindingsJson = System.Text.Json.JsonSerializer.Serialize(await _db.BindProfilesAsync([task.TargetId], false, dto.ProfileId.HasValue ? new Dictionary<Guid, Guid>{{task.TargetId,dto.ProfileId.Value}} : null, allowNative:true)); }
            catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
            if (!string.IsNullOrWhiteSpace(dto.PersonalAccessToken)) {
                var credential = new RepositoryCredential { OwnerUserId = _db.ActorUserId, RepositoryUrl = repositoryUrl,
                    EncryptedSecret = _crypto.Encrypt(dto.PersonalAccessToken), AllowBackgroundUse = true };
                _db.RepositoryCredentials.Add(credential); task.RepositoryCredentialId = credential.Id; task.EncryptedToken = "";
            } else await _db.RepositoryTokenAsync(task, _crypto, true);
        }
        await _db.SaveChangesAsync(); return Ok(ToView(task));
    }

    [HttpPut("bulk")]
    public async Task<IActionResult> BulkUpdate([FromBody] BulkUpdateSchemaPollingTasksDto dto)
    {
        if (dto.TaskIds is null || dto.TaskIds.Length == 0) return BadRequest(new { message = "Select at least one task." });
        if (dto.PollIntervalMinutes is < 15) return BadRequest(new { message = "PollIntervalMinutes must be at least 15." });
        if (dto.PollIntervalMinutes is null && dto.Enabled is null && dto.ObjectTypes is null && dto.Comparison is null && dto.IgnoreDefaultConstraintNames is null)
            return BadRequest(new { message = "Choose at least one setting to update." });
        var ids = dto.TaskIds.Distinct().ToArray();
        var tasks = await _db.SchemaPollingTasks.Where(t => ids.Contains(t.Id)).ToListAsync();
        if (tasks.Count != ids.Length) return NotFound(new { message = "One or more selected tasks are unavailable. Refresh tasks and try again." });

        // Validate every merged scope before changing any tracked task, then save the batch atomically.
        var options = new Dictionary<Guid, string>();
        if (dto.ObjectTypes is not null || dto.Comparison is not null || dto.IgnoreDefaultConstraintNames is not null)
        {
            try
            {
                foreach (var task in tasks)
                {
                    var current = SchemaPollingOptions.Read(task.OptionsJson);
                    var updated = (current with {
                        ObjectTypes = dto.ObjectTypes ?? current.ObjectTypes,
                        Comparison = dto.Comparison ?? current.Comparison,
                        IgnoreDefaultConstraintNames = dto.IgnoreDefaultConstraintNames ?? current.IgnoreDefaultConstraintNames
                    }).Validate();
                    var target = await _db.Targets.SingleOrDefaultAsync(t => t.Id == task.TargetId);
                    if (target is null) return NotFound();
                    options[task.Id] = System.Text.Json.JsonSerializer.Serialize(OptionsFor(target.Engine, updated));
                }
            }
            catch (InvalidOperationException ex) { return BadRequest(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
        }
        var now = DateTime.UtcNow;
        foreach (var task in tasks)
        {
            if (dto.PollIntervalMinutes.HasValue) task.PollIntervalMinutes = dto.PollIntervalMinutes.Value;
            if (dto.Enabled.HasValue) task.Enabled = dto.Enabled.Value;
            if (options.TryGetValue(task.Id, out var json)) task.OptionsJson = json;
            task.UpdatedAtUtc = now;
        }
        await _db.SaveChangesAsync();
        return Ok(tasks.Select(ToView).ToArray());
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var task = await _db.SchemaPollingTasks.FindAsync(id);
        if (task is null) return NotFound();
        if (await _db.SchemaPollingRuns.AnyAsync(r => r.TaskId == id && SchemaPollingWorker.ActiveStatuses.Contains(r.Status))) return Conflict(new { message = "The task has an active run." });
        _db.SchemaPollingTasks.Remove(task); await _db.SaveChangesAsync(); return NoContent();
    }

    [HttpPost("{id:guid}/run-now")]
    public async Task<IActionResult> RunNow(Guid id, CancellationToken ct = default)
    {
        var result = await StartRunAsync(id, ct);
        return result.RunId is { } runId ? Accepted(new { runId }) : StatusCode(result.StatusCode, new { message = result.Error });
    }

    [HttpPost("run-now")]
    public async Task<ActionResult<SchemaPollingStartResult[]>> RunSelected([FromBody] RunSchemaPollingTasksDto request, CancellationToken ct)
    {
        if (request.TaskIds is not { Length: > 0 } || request.TaskIds.Contains(Guid.Empty))
            return BadRequest(new { message = "Select at least one valid Git Sync task." });

        var results = new List<SchemaPollingStartResult>();
        foreach (var id in request.TaskIds.Distinct()) results.Add(await StartRunAsync(id, ct));
        return Accepted(results.ToArray());
    }

    private async Task<SchemaPollingStartResult> StartRunAsync(Guid id, CancellationToken ct)
    {
        var target = await (from task in _db.SchemaPollingTasks.AsNoTracking()
                            join connection in _db.Targets.AsNoTracking() on task.TargetId equals connection.Id
                            where task.Id == id select connection).SingleOrDefaultAsync(ct);
        if (target is null) return new(id, null, StatusCodes.Status404NotFound, "The task is unavailable.");
        if (!await _db.EnvironmentAllowedAsync(target, WorkspacePermission.Query | WorkspacePermission.ManageConnections, ct))
            return new(id, null, StatusCodes.Status403Forbidden, "The connection is unavailable in this workspace or environment.");
        try { return new(id, await _worker.RunNowAsync(id, ct), StatusCodes.Status202Accepted); }
        catch (KeyNotFoundException) { return new(id, null, StatusCodes.Status404NotFound, "The task is unavailable."); }
        catch (InvalidOperationException ex) { return new(id, null, StatusCodes.Status409Conflict, ErrorRedactor.Sanitize(ex.Message)); }
    }

    [HttpPost("{id:guid}/runs/{runId:guid}/cancel")]
    public Task<IActionResult> CancelRun(Guid id, Guid runId, CancellationToken ct) => ChangeRunAsync(id, runId, false, ct);

    [HttpPost("{id:guid}/runs/{runId:guid}/retry")]
    public Task<IActionResult> RetryRun(Guid id, Guid runId, CancellationToken ct) => ChangeRunAsync(id, runId, true, ct);

    private async Task<IActionResult> ChangeRunAsync(Guid id, Guid runId, bool retry, CancellationToken ct)
    {
        var item = await (from task in _db.SchemaPollingTasks.AsNoTracking()
                          join target in _db.Targets.AsNoTracking() on task.TargetId equals target.Id
                          join run in _db.SchemaPollingRuns.AsNoTracking() on task.Id equals run.TaskId
                          where task.Id == id && run.Id == runId
                          select new { Target = target, run.SourceEnvironment }).SingleOrDefaultAsync(ct);
        if (item is null) return NotFound();
        if (!await _db.EnvironmentAllowedAsync(item.Target, WorkspacePermission.Query | WorkspacePermission.ManageConnections, ct)
            || !await EnvironmentVisibility.EnvironmentAsync(_db, item.SourceEnvironment, WorkspacePermission.Query, ct)
            || !await EnvironmentVisibility.EnvironmentAsync(_db, item.SourceEnvironment, WorkspacePermission.ManageConnections, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { message = "This run is unavailable in this workspace or environment." });
        try
        {
            if (retry) return Accepted(new { runId = await _worker.RetryRunAsync(id, runId, ct) });
            await _worker.CancelRunAsync(id, runId, ct);
            return NoContent();
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { message = "The run changed. Refresh and try again." }); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ErrorRedactor.Sanitize(ex.Message) }); }
    }

    [HttpGet("{id:guid}/runs")]
    public async Task<IActionResult> Runs(Guid id, [FromQuery] int take = 100)
    {
        var task=await _db.SchemaPollingTasks.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==id);if(task is null)return NotFound();
        var runs = await _db.SchemaPollingRuns.Where(r => r.TaskId == id).OrderByDescending(r => r.StartedAtUtc).Take(Math.Clamp(take, 1, 500)).ToListAsync();
        var visible=new List<SchemaPollingRun>();foreach(var run in runs)if(await EnvironmentVisibility.EnvironmentAsync(_db,run.SourceEnvironment,WorkspacePermission.Query))visible.Add(run);runs=visible;
        return Ok(runs.Select(r => new SchemaPollingRunView(r.Id, r.TaskId, r.ScheduledAtUtc, r.StartedAtUtc, r.FinishedAtUtc, r.Status, r.ObjectCount, r.AddedCount, r.ChangedCount, r.RemovedCount, r.AttemptCount, r.RetryAtUtc, r.CommitHash, r.Error is null ? null : ErrorRedactor.Sanitize(r.Error), r.OutOfBand, r.BaselineRevision, r.CaptureAttemptCount)));
    }

    private async Task<(string Url, string Token, Guid? ProfileId)> ResolveRepository(string? repositoryUrl, string? personalAccessToken, Guid? credentialSourceTaskId, Guid? profileId = null)
    {
        if (profileId.HasValue && string.IsNullOrWhiteSpace(personalAccessToken)) {
            var profile = await _db.RepositoryCredentials.SingleOrDefaultAsync(p => p.Id == profileId && !p.Disabled && p.AllowBackgroundUse)
                ?? throw new InvalidOperationException("The repository credential is unavailable.");
            var requestedUrl = string.IsNullOrWhiteSpace(repositoryUrl) ? profile.RepositoryUrl : GitRepositoryValidation.NormalizeHttpsUrl(repositoryUrl.Trim());
            if (new Uri(requestedUrl).AbsoluteUri != new Uri(profile.RepositoryUrl).AbsoluteUri) throw new InvalidOperationException("A saved credential can only be used for its configured repository.");
            await _db.RecordCredentialUseAsync(profile.Id, "UseRepository");
            return (profile.RepositoryUrl, _crypto.Decrypt(profile.EncryptedSecret), profile.Id);
        }
        SchemaPollingTask? source = null;
        if (credentialSourceTaskId.HasValue)
            source = await _db.SchemaPollingTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == credentialSourceTaskId.Value)
                ?? throw new InvalidOperationException("The saved repository task no longer exists. Choose another repository or enter a PAT.");

        var url = string.IsNullOrWhiteSpace(repositoryUrl) ? source?.RepositoryUrl : repositoryUrl.Trim();
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("RepositoryUrl is required.");
        url = GitRepositoryValidation.NormalizeHttpsUrl(url);
        if (!string.IsNullOrWhiteSpace(personalAccessToken)) return (url, personalAccessToken, null);
        if (source is null) throw new InvalidOperationException("Enter a personal access token or choose a saved Git repository.");
        var savedUrl = GitRepositoryValidation.NormalizeHttpsUrl(source.RepositoryUrl);
        if (!new Uri(url).AbsoluteUri.Equals(new Uri(savedUrl).AbsoluteUri, StringComparison.Ordinal))
            throw new InvalidOperationException("The saved PAT can only be reused with its saved repository URL. Enter a PAT for a different repository.");
        return (url, await _db.RepositoryTokenAsync(source, _crypto), source.RepositoryCredentialId);
    }

    private static SchemaPollingOptions OptionsFor(string engine, SchemaPollingOptions options) => engine == DatabaseEngines.SqlServer
        ? options : options with { ObjectTypes = NativeSchema.Types(engine, options.ObjectTypes) };

    private static SchemaPollingTaskView ToView(SchemaPollingTask t) => new(t.Id, t.TargetId, t.PollIntervalMinutes, t.RepositoryUrl, t.Branch, t.CreatedBy, t.Enabled, t.NextDueAtUtc, t.CreatedAtUtc, t.UpdatedAtUtc, t.Alias, SchemaPollingOptions.Read(t.OptionsJson));
    private static bool ValidAlias(string? alias) => alias is not null && System.Text.RegularExpressions.Regex.IsMatch(alias.Trim(), @"^[A-Za-z0-9][A-Za-z0-9_-]{0,47}$");
}
