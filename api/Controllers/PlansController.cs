using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/plans")]
public sealed class PlansController(AppDbContext db, DeploymentPlanner planner) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(CreatePlanRequest request)
    {
        if (request.TargetIds is not { Length: > 0 } || !Enum.IsDefined(request.Mode)) return BadRequest(new { message = "Select connections and a supported mode." });
        var submission=await ApiIdempotency.BeginAsync(db,HttpContext,"plans",request);
        try {
            if(submission.ReplayId is {} existing){var saved=await DeploymentPlanner.GetAsync(db,existing);return Ok(new{saved.Id,saved.ReleaseId,saved.Sha256,document=DeploymentPlanner.Read(saved)});}
            var release = await ReleaseService.GetAsync(db, request.ReleaseId);
            var bindings = await db.BindProfilesAsync(request.TargetIds, request.Mode != DeployMode.DryRunCompile, request.ProfileSelections, allowNative:true);
            var plan = await planner.FreezeAsync(db, release, request, bindings, HttpContext.RequestAborted);
            var actual=await submission.CommitAsync(plan.Id);if(actual!=plan.Id)plan=await DeploymentPlanner.GetAsync(db,actual);
            return Ok(new { plan.Id, plan.ReleaseId, plan.Sha256, document = DeploymentPlanner.Read(plan) });
        } catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        if ((db.Permissions & (WorkspacePermission.Query | WorkspacePermission.Deploy | WorkspacePermission.Approve)) == 0) return Forbid();
        var plan = await db.DeploymentPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id);
        if (plan is null) return NotFound();
        var document=DeploymentPlanner.Read(plan);
        if((await EnvironmentVisibility.TargetsAsync(db,document.Targets.Select(t=>t.TargetId),WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve,document)).Count==0)return Forbid();
        return Ok(new { plan.Id, plan.ReleaseId, plan.Sha256, plan.ContentJson, document });
    }
    [HttpGet("{id:guid}/export")]
    public async Task<IActionResult> Export(Guid id)
    {
        if ((db.Permissions & (WorkspacePermission.Query | WorkspacePermission.Deploy | WorkspacePermission.Approve)) == 0) return Forbid();
        var plan = await db.DeploymentPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id);
        if (plan is null) return NotFound();
        var document=DeploymentPlanner.Read(plan);
        if((await EnvironmentVisibility.TargetsAsync(db,document.Targets.Select(t=>t.TargetId),WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve,document)).Count==0)return Forbid();
        return File(System.Text.Encoding.UTF8.GetBytes(plan.ContentJson), "application/json", $"plan-{plan.Id}.json");
    }
}
