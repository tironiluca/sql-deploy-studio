using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Controllers {
  [ApiController]
  [Route("api/auth")]
  public class AuthController : ControllerBase {
    private readonly IAuthorizationService _authz;
    public AuthController(IAuthorizationService authz) { _authz = authz; }

    // Lets the UI know up front whether the current user is in the
    // approver AD group, so it can hide/disable Approve & Reject instead of
    // letting them click through to an opaque 403 - see DeploymentsController.
    [HttpGet("me")]
    public async Task<IActionResult> Me() {
      var result = await _authz.AuthorizeAsync(User, "CanApprove");
      var access = HttpContext?.RequestServices.GetService<Services.WorkspaceAccess>();
      return Ok(new { name = User?.Identity?.Name, canApprove = result.Succeeded &&
        (access is null || access.Permissions.HasFlag(WorkspacePermission.Approve)),
        canApproveOwnRequests = result.Succeeded && access?.CanApproveOwnRequests == true, userId = access?.UserId,
        workspaceId = access?.WorkspaceId, workspaces = access?.Workspaces });
    }
  }
}
