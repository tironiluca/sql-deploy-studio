using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using System.Text;
using SqlDeploy.Api.Persistence;
namespace SqlDeploy.Api.Controllers {
  public sealed record MigrationLintView(string Version, string File, string? Worst, MigrationFinding[] Findings);

  [ApiController]
  [Route("api/[controller]")]
  public class MigrationsController : ControllerBase {
    // Serialize file mutations, including legacy save/upload, so stale editors
    // cannot replace or delete a newer script in this API process.
    private static readonly object FileGate = MigrationParser.FileAccessLock;
    private readonly IWebHostEnvironment _env;
    private readonly MigrationParser _parser;
    private readonly SqlDeploy.Api.Persistence.AppDbContext? _db;
    private readonly WorkspaceAccess? _access;
    public MigrationsController(IWebHostEnvironment env, MigrationParser parser, SqlDeploy.Api.Persistence.AppDbContext? db = null, WorkspaceAccess? access = null) {
      _env = env; _db = db; _access = access;
      _parser = parser;
    }

    private string MigrationsPath => _db?.MigrationPath(_env.ContentRootPath) ?? Path.Combine(_env.ContentRootPath, "Migrations");

    private static bool IsScriptName(string name) => !string.IsNullOrWhiteSpace(name)
      && !name.StartsWith('.') && name == name.Trim()
      && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
      && !name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c));

    private MigrationScriptView Script(string name, string content, string? directory = null) {
      var metadata = MigrationMetadataStore.Read(directory ?? MigrationsPath).GetValueOrDefault(name) ?? MigrationMetadata.Empty;
      return new(name, MigrationParser.VersionOf(name), content, MigrationMetadataStore.Revision(content, metadata),
        metadata.Topic, metadata.ReleaseVersion, metadata.Step);
    }

    private void SetMetadata(string name, MigrationMetadata value) {
      var metadata = MigrationMetadataStore.Read(MigrationsPath);
      if (value == MigrationMetadata.Empty) metadata.Remove(name); else metadata[name] = value;
      MigrationMetadataStore.Write(MigrationsPath, metadata);
    }

    private const string MetadataError = "Topic and version group must be at most 100 characters; step must be a non-negative integer.";

    // Publish a complete file at once. Readers must never see half-written SQL.
    private static void WriteScript(string path, byte[] bytes) {
      var temporary = Path.Combine(Path.GetDirectoryName(path)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
      try { System.IO.File.WriteAllBytes(temporary, bytes); System.IO.File.Move(temporary, path, overwrite: true); }
      finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
    }

    [HttpGet("{fileName}")]
    public IActionResult GetByFile(string fileName) {
      if (!IsScriptName(fileName)) return BadRequest(new { message = "Choose a .sql file name without a path." });
      lock (FileGate) {
        var path = Path.Combine(MigrationsPath, fileName);
        if (!System.IO.File.Exists(path)) return NotFound(new { message = "The migration no longer exists. Refresh the list." });
        return Ok(Script(fileName, System.IO.File.ReadAllText(path)));
      }
    }

    [HttpPut("{fileName}")]
    public IActionResult Update(string fileName, [FromBody] UpdateMigrationRequest request) {
      if (!IsScriptName(fileName)) return BadRequest(new { message = "Choose a .sql file name without a path." });
      if (request is null || string.IsNullOrWhiteSpace(request.Content)) return BadRequest(new { message = "The migration is empty." });
      if (Encoding.UTF8.GetByteCount(request.Content) > 10 * 1024 * 1024) return BadRequest(new { message = "The migration is larger than 10 MB." });
      if (string.IsNullOrWhiteSpace(request.Revision)) return BadRequest(new { message = "Read the migration before updating it." });
      if (request.Metadata is { IsValid: false }) return BadRequest(new { message = MetadataError });
      lock (FileGate) {
        var path = Path.Combine(MigrationsPath, fileName);
        if (!System.IO.File.Exists(path)) return NotFound(new { message = "The migration no longer exists. Refresh the list." });
        if (Script(fileName, System.IO.File.ReadAllText(path)).Revision != request.Revision)
          return Conflict(new { message = "The migration changed since you opened it. Reopen it before saving; keep a copy of your edits." });
        WriteScript(path, Encoding.UTF8.GetBytes(request.Content));
        if (request.Metadata is not null) SetMetadata(fileName, request.Metadata.Normalize());
        return Ok(Script(fileName, request.Content));
      }
    }

    [HttpDelete("{fileName}")]
    public IActionResult Delete(string fileName, [FromQuery] string? revision) {
      if (!IsScriptName(fileName)) return BadRequest(new { message = "Choose a .sql file name without a path." });
      if (string.IsNullOrWhiteSpace(revision)) return BadRequest(new { message = "Read the migration before deleting it." });
      lock (FileGate) {
        var path = Path.Combine(MigrationsPath, fileName);
        if (!System.IO.File.Exists(path)) return NotFound(new { message = "The migration no longer exists. Refresh the list." });
        if (Script(fileName, System.IO.File.ReadAllText(path)).Revision != revision)
          return Conflict(new { message = "The migration changed since you opened it. Reopen it before deleting." });
        System.IO.File.Delete(path);
        SetMetadata(fileName, MigrationMetadata.Empty);
        return NoContent();
      }
    }

    // Uploaded scripts stay in the migrations folder, so a deployment that
    // doesn't name its versions re-runs every old script a target is missing.
    // This lets the Deploy/Pipelines pages pick exactly which scripts to ship.
    [HttpGet]
    public IActionResult List() {
      return Ok(ListIn(MigrationsPath));
    }

    private MigrationFileView[] ListIn(string dir) {
      lock (FileGate) return _parser.Load(dir)
        .Select(m => new MigrationFileView(m.FileName, m.Version, !string.IsNullOrWhiteSpace(m.DownSql),
          System.IO.File.GetLastWriteTimeUtc(Path.Combine(dir, m.FileName)), m.Topic, m.ReleaseVersion, m.Step,
          Script(m.FileName, System.IO.File.ReadAllText(Path.Combine(dir, m.FileName)), dir).Revision))
        .ToArray();
    }

    public sealed record MetadataItem(string File, string Revision, MigrationMetadata Metadata);
    public sealed record BulkMetadataRequest(MetadataItem[] Scripts);
    [HttpPut("metadata")]
    public IActionResult UpdateMetadata(BulkMetadataRequest request) {
      if (request?.Scripts is not { Length: > 0 and <= 100 } items || items.Any(i => i is null || !IsScriptName(i.File)
          || string.IsNullOrWhiteSpace(i.Revision) || i.Metadata is null || !i.Metadata.IsValid)
          || items.Select(i => i.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
        return BadRequest(new { message = "Choose 1 to 100 distinct scripts with their revisions. " + MetadataError });
      lock (FileGate) {
        foreach (var item in items) {
          var path = Path.Combine(MigrationsPath, item.File);
          if (!System.IO.File.Exists(path)) return NotFound(new { message = $"Migration {item.File} no longer exists. Refresh the list." });
          if (Script(item.File, System.IO.File.ReadAllText(path)).Revision != item.Revision)
            return Conflict(new { message = $"Migration {item.File} changed. Refresh before applying metadata. No metadata was updated." });
        }
        var metadata = MigrationMetadataStore.Read(MigrationsPath);
        foreach (var item in items) {
          var value = item.Metadata.Normalize();
          if (value == MigrationMetadata.Empty) metadata.Remove(item.File); else metadata[item.File] = value;
        }
        MigrationMetadataStore.Write(MigrationsPath, metadata);
        return Ok(ListIn(MigrationsPath));
      }
    }

    private bool CanImportPersonal => _access is not null && _access.WorkspaceId.StartsWith("project:")
      && _access.Permissions.HasFlag(WorkspacePermission.Deploy);
    private string PersonalPath => AppDbContext.WorkspaceMigrationPath(_env.ContentRootPath, "user:" + _access!.UserId);

    [HttpGet("personal")]
    public IActionResult Personal() => CanImportPersonal ? Ok(ListIn(PersonalPath)) : Forbid();

    [HttpGet("personal/{fileName}")]
    public IActionResult PersonalScript(string fileName) {
      if (!CanImportPersonal) return Forbid();
      if (!IsScriptName(fileName)) return BadRequest(new { message = "Choose a .sql file name without a path." });
      lock (FileGate) {
        var path = Path.Combine(PersonalPath, fileName);
        return System.IO.File.Exists(path) ? Ok(Script(fileName, System.IO.File.ReadAllText(path), PersonalPath)) : NotFound();
      }
    }

    public sealed record ImportItem(string File, string Revision);
    public sealed record ImportPersonalRequest(ImportItem[] Scripts);
    [HttpPost("from-personal")]
    public IActionResult ImportPersonal(ImportPersonalRequest request) {
      if (!CanImportPersonal) return Forbid();
      if (request?.Scripts is not { Length: > 0 and <= 100 } items || items.Any(i => i is null || !IsScriptName(i.File) || string.IsNullOrWhiteSpace(i.Revision))
          || items.Select(i => i.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
        return BadRequest(new { message = "Choose 1 to 100 distinct personal scripts with their revisions." });
      lock (FileGate) {
        var source = _parser.Load(PersonalPath);
        var destination = _parser.Load(MigrationsPath);
        var metadata = MigrationMetadataStore.Read(MigrationsPath);
        var copies = new List<MigrationScriptView>();
        foreach (var item in items) {
          var migration = source.SingleOrDefault(m => m.FileName == item.File);
          if (migration is null) return NotFound(new { message = $"Personal migration {item.File} no longer exists. Refresh the list." });
          var script = Script(item.File, System.IO.File.ReadAllText(Path.Combine(PersonalPath, item.File)), PersonalPath);
          if (script.Revision != item.Revision) return Conflict(new { message = $"Personal migration {item.File} changed. Refresh before copying." });
          if (source.Count(m => m.Version == migration.Version) != 1 || copies.Any(m => m.Version == migration.Version))
            return Conflict(new { message = $"Personal migration ID {migration.Version} is used more than once." });
          var collisions = destination.Where(m => m.Version == migration.Version || string.Equals(m.FileName, item.File, StringComparison.OrdinalIgnoreCase)).ToArray();
          var existing = collisions.FirstOrDefault();
          if (collisions.Length > 1 || existing is not null && (existing.FileName != item.File || Script(existing.FileName,
              System.IO.File.ReadAllText(Path.Combine(MigrationsPath, existing.FileName))).Revision != script.Revision))
            return Conflict(new { message = $"Migration {item.File} conflicts with project script {existing!.FileName}. Resolve the conflict before copying." });
          copies.Add(script);
        }
        foreach (var script in copies) {
          var value = new MigrationMetadata(script.Topic, script.ReleaseVersion, script.Step);
          if (value == MigrationMetadata.Empty) metadata.Remove(script.File); else metadata[script.File] = value;
        }
        // Persist metadata first so a filesystem failure partway through copying
        // SQL remains retryable: any completed copy already has its revision.
        MigrationMetadataStore.Write(MigrationsPath, metadata);
        foreach (var script in copies) {
          var path = Path.Combine(MigrationsPath, script.File);
          if (!System.IO.File.Exists(path)) WriteScript(path, Encoding.UTF8.GetBytes(script.Content));
        }
        return Ok(new { versions = copies.Select(s => s.Version).ToArray() });
      }
    }

    // Static checks over every migration file (or just the requested versions).
    // Advisory only - see MigrationLinter. Findings carry line numbers relative
    // to the Up or Down script, not the file.
    [HttpGet("lint")]
    public IActionResult Lint([FromQuery] string[]? versions, [FromQuery] string engine = DatabaseEngines.SqlServer)
    {
        if (!DatabaseEngines.IsSupported(engine)) return BadRequest(new { message = "Choose a supported database engine." });
        var wanted = versions is { Length: > 0 } ? versions.ToHashSet(StringComparer.Ordinal) : null;
        var items = _parser.Load(MigrationsPath)
            .Where(m => wanted is null || wanted.Contains(m.Version))
            .OrderBy(m => m.Version, StringComparer.Ordinal).ThenBy(m => m.FileName, StringComparer.Ordinal)
            .Select(m =>
            {
                var findings = MigrationLinter.Analyze(m, engine).ToArray();
                return new MigrationLintView(m.Version, m.FileName, MigrationLinter.Worst(findings), findings);
            }).ToArray();
        return Ok(items);
    }

    // Rewrites script text so it passes the transaction policy (see MigrationAdapter).
    // Nothing is saved: the caller reviews the result and saves it like any other script.
    [HttpPost("adapt")]
    public IActionResult Adapt([FromBody] AdaptMigrationRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Content)) return BadRequest(new { message = "The migration is empty." });
        if (Encoding.UTF8.GetByteCount(request.Content) > 10 * 1024 * 1024) return BadRequest(new { message = "The migration is larger than 10 MB." });
        if (!DatabaseEngines.IsSupported(request.Engine)) return BadRequest(new { message = "Choose a supported database engine." });
        return Ok(MigrationAdapter.Adapt(request.Content, request.FileName, request.Engine));
    }

    // Saves migration text (for example a Schema Compare draft) as a new file.
    // Unlike "upload", this refuses to overwrite a file, or to reuse a version
    // another file already has, unless overwrite is explicitly requested.
    [HttpPost]
    public IActionResult Save([FromBody] SaveMigrationRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Content)) return BadRequest(new { message = "The migration is empty." });
        if (request.Metadata is { IsValid: false }) return BadRequest(new { message = MetadataError });
        if (System.Text.Encoding.UTF8.GetByteCount(request.Content) > 10 * 1024 * 1024) return BadRequest(new { message = "The migration is larger than 10 MB." });
        var name = Path.GetFileName((request.FileName ?? string.Empty).Trim());
        if (name.Length == 0) return BadRequest(new { message = "A file name is required." });
        var safe = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
        if (!safe.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) safe += ".sql";
        if (safe.StartsWith('.') || safe.Length > 150) return BadRequest(new { message = "Choose a shorter file name that does not start with a dot." });

        var dir = MigrationsPath;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, safe);
        var version = MigrationParser.VersionOf(safe);
        lock (FileGate) {
            if (!request.Overwrite)
            {
                if (System.IO.File.Exists(path)) return Conflict(new { message = $"A migration named {safe} already exists." });
                var sameVersion = _parser.Load(dir).FirstOrDefault(m => m.Version == version);
                if (sameVersion is not null) return Conflict(new { message = $"Version {version} is already used by {sameVersion.FileName}. Choose a different version." });
            }
            WriteScript(path, Encoding.UTF8.GetBytes(request.Content));
            if (request.Metadata is not null) SetMetadata(safe, request.Metadata.Normalize());
        }
        return Ok(new MigrationUploadView(safe, version));
    }

    [HttpPost("upload")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> Upload([FromForm] IFormFile file) {
      if (file == null || file.Length == 0) return BadRequest("No file");
      if (!file.FileName.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) return BadRequest("Only .sql files allowed");
      var safe = string.Join("_", file.FileName.Split(Path.GetInvalidFileNameChars()));
      var dir = MigrationsPath;
      Directory.CreateDirectory(dir);
      var path = Path.Combine(dir, safe);
      if (file.Length > 10 * 1024 * 1024) return BadRequest("The migration is larger than 10 MB.");
      await using var buffer = new MemoryStream();
      await file.CopyToAsync(buffer);
      lock (FileGate) { WriteScript(path, buffer.ToArray()); }
      return Ok(new MigrationUploadView(safe, MigrationParser.VersionOf(safe)));
    }
  }
}
