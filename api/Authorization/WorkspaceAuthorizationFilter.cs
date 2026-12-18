using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Authorization;

public sealed class WorkspaceAuthorizationFilter(WorkspaceAccess access, Persistence.AppDbContext? db = null) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (db is not null && context.HttpContext.Request.Headers.TryGetValue("X-SqlDeploy-Profiles", out var header)) {
            try {
                if (header.ToString().Length > 32000) throw new System.Text.Json.JsonException();
                db.SelectedProfiles = System.Text.Json.JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(header.ToString()) ?? new();
            } catch (System.Text.Json.JsonException) {
                context.Result = new BadRequestObjectResult(new { message = "Credential selections must map target IDs to profile IDs." }); return;
            }
        }
        var controller = context.RouteData.Values["controller"]?.ToString() ?? "";
        var action = context.RouteData.Values["action"]?.ToString() ?? "";
        var permission = Required(controller, action, context.HttpContext.Request.Method);
        if(context.HttpContext.User.Identity?.AuthenticationType==AutomationAccess.Scheme) {
            if(!AutomationAccess.AllowsApi(controller,action,context.HttpContext.Request.Method)){context.Result=new ObjectResult(new{message="This API action is outside the automation scope."}){StatusCode=403};return;}
            if(context.HttpContext.Request.Method=="POST" && controller is "Deployments" or "Releases" or "Plans" or "GitReleases" && !context.HttpContext.Request.Headers.ContainsKey("Idempotency-Key")){context.Result=new BadRequestObjectResult(new{message="Automation submissions require Idempotency-Key."});return;}
        }
        if ((access.Permissions & permission) != permission)
        {
            context.Result = new ObjectResult(new { message = "Your workspace role does not allow this action." }) { StatusCode = 403 };
            return;
        }
        await next();
    }

    internal static WorkspacePermission Required(string controller, string action, string method) => controller switch
    {
        "Auth" or "Workspace" or "Account" => 0,
        "Ownership" => 0,
        "ReferenceData" when action=="Migration" => WorkspacePermission.Query|WorkspacePermission.Deploy,
        "ReferenceData" => WorkspacePermission.Query,
        "GitReleases" when action=="Import" => WorkspacePermission.Deploy,
        "GitReleases" => WorkspacePermission.Deploy|WorkspacePermission.ManageConnections,
        "AutomationIdentities" => WorkspacePermission.ManageMembers,
        "Dashboard" when action=="Probe"=>WorkspacePermission.Query,
        "DriftPolicies" when action is "Save" or "Update"=>WorkspacePermission.Query|WorkspacePermission.ManageMembers,
        "DriftPolicies" when action is "Migration" or "Freeze"=>WorkspacePermission.Query|WorkspacePermission.Deploy,
        "DriftPolicies"=>WorkspacePermission.Query,
        "Impact"=>WorkspacePermission.Query,
        "Inbox"=>WorkspacePermission.Query,
        "Operations" when action=="Host"=>0,
        "Operations"=>WorkspacePermission.Query,
        "Backups"=>0,
        "Retention"=>WorkspacePermission.Query,
        "ExternalBackups"=>WorkspacePermission.Query|WorkspacePermission.Deploy,
        "LogReplay"=>WorkspacePermission.Query,
        "Templates" when method!="GET"=>WorkspacePermission.Deploy,
        "RunEvidence" when action=="Status" => WorkspacePermission.View,
        "RunEvidence" => WorkspacePermission.Query,
        "ProjectGroups"=>WorkspacePermission.ManageMembers,
        "EnvironmentPolicies" when method!="GET"=>WorkspacePermission.ManageMembers,
        "Releases" when method != "GET" => WorkspacePermission.Deploy,
        "Releases" => WorkspacePermission.View,
        "Plans" when method != "GET" => WorkspacePermission.Deploy,
        "Plans" => WorkspacePermission.View,
        "DeploymentRecovery" when method != "GET" => WorkspacePermission.Deploy | WorkspacePermission.Query | WorkspacePermission.Approve,
        "Targets" when action == "Query" => WorkspacePermission.Query,
        "Targets" when action == "Test" => WorkspacePermission.Query,
        "Targets" when action == "DiscoverDatabases" => WorkspacePermission.ManageConnections | WorkspacePermission.Query,
        "Targets" or "TargetsBulk" when method is not "GET" => WorkspacePermission.ManageConnections,
        "Queries" or "Explorer" or "Mcp" => WorkspacePermission.Query,
        "Deployments" when action is "Approve" or "Reject" or "Preview" => WorkspacePermission.Approve,
        "Deployments" when method != "GET" => WorkspacePermission.Deploy,
        "Pipelines" when method != "GET" => WorkspacePermission.Deploy,
        "DatabaseClone" => WorkspacePermission.Deploy | WorkspacePermission.Query,
        "CloneJobs" when action is "Create" or "Cleanup" => WorkspacePermission.Deploy|WorkspacePermission.Query|WorkspacePermission.ManageConnections,
        "CloneJobs" => WorkspacePermission.Deploy|WorkspacePermission.Query,
        "Fleet" when action == "Verify" => WorkspacePermission.Deploy | WorkspacePermission.Query,
        "Fleet" when action is "PreviewOrphanedHistory" or "DeleteOrphanedHistory" => WorkspacePermission.Deploy | WorkspacePermission.Query,
        "SchemaCompare" when action is "CreateNameOverrides" or "DeleteNameOverride" => WorkspacePermission.ManageConnections,
        "Fleet" or "SchemaCompare" when action is not "ListNameOverrides" => WorkspacePermission.Query,
        "SchemaSnapshots" when action == "Create" => WorkspacePermission.Query,
        "SchemaSnapshots" when method == "DELETE" => WorkspacePermission.Deploy,
        "SchemaPolling" when action == "Queue" => WorkspacePermission.Query,
        "SchemaPolling" when method != "GET" => WorkspacePermission.ManageConnections | WorkspacePermission.Query,
        "Migrations" when method != "GET" => WorkspacePermission.Deploy,
        "Notifications" when method != "GET" => WorkspacePermission.ManageMembers,
        _ => WorkspacePermission.View
    };
}
