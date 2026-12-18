using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/releases")]
public sealed class ReleasesController(AppDbContext db, MigrationParser parser, IWebHostEnvironment environment) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List() => Ok(await db.ReleaseBundles.AsNoTracking().OrderByDescending(r => r.CreatedAtUtc).Take(200)
        .Select(r => new { r.Id, r.Name, r.Sha256, r.ParentReleaseId, r.CreatedAtUtc }).ToArrayAsync());

    [HttpPost]
    public async Task<IActionResult> Freeze(FreezeReleaseRequest request)
    {
        var submission=await ApiIdempotency.BeginAsync(db,HttpContext,"releases",request);
        try {
            if(submission.ReplayId is {} existing){var saved=await ReleaseService.GetAsync(db,existing);return Ok(new{saved.Id,saved.Name,saved.Sha256,saved.ParentReleaseId});}
            var release = await ReleaseService.FreezeAsync(db, parser, db.MigrationPath(environment.ContentRootPath), request);
            var actual=await submission.CommitAsync(release.Id);if(actual!=release.Id)release=await ReleaseService.GetAsync(db,actual);
            return Ok(new { release.Id, release.Name, release.Sha256, release.ParentReleaseId });
        } catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        if ((db.Permissions & (WorkspacePermission.Query | WorkspacePermission.Deploy | WorkspacePermission.Approve)) == 0) return Forbid();
        var release = await db.ReleaseBundles.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id);
        if (release is null) return NotFound();
        return Ok(new { release.Id, release.Name, release.Sha256, release.ParentReleaseId, release.CreatedAtUtc, release.ContentJson, document = ReleaseService.Read(release) });
    }

    [HttpGet("{id:guid}/export")]
    public async Task<IActionResult> Export(Guid id)
    {
        if ((db.Permissions & (WorkspacePermission.Query | WorkspacePermission.Deploy | WorkspacePermission.Approve)) == 0) return Forbid();
        var release = await db.ReleaseBundles.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id);
        if (release is null) return NotFound();
        ReleaseService.Read(release);
        return File(System.Text.Encoding.UTF8.GetBytes(release.ContentJson), "application/json", $"release-{release.Id}.json");
    }
}
