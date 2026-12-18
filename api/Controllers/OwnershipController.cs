using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/ownership")]
public sealed class OwnershipController(IDbContextFactory<AppDbContext> factory, WorkspaceAccess access) : ControllerBase
{
    [HttpPost("preview")]
    public async Task<IActionResult> Preview(OwnershipRequest request)
    {
        try { return Ok(await new OwnershipService(factory).PreviewAsync(access,request)); }
        catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
    }
    public sealed record ApplyRequest(string Fingerprint);
    [HttpPost("{id:guid}/apply")]
    public async Task<IActionResult> Apply(Guid id, ApplyRequest request)
    {
        try {await new OwnershipService(factory).ApplyAsync(access,id,request.Fingerprint);return NoContent();}
        catch(InvalidOperationException ex){return Conflict(new{message=ex.Message});}
    }
}
