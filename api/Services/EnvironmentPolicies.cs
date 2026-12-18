using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class EnvironmentPolicies
{
    public static string EnvironmentKey(string? environment)=>(environment ?? "").Trim().ToLowerInvariant();
    public static PolicyRules Read(EnvironmentPolicy policy)=>ReleaseService.Hash(policy.ContentJson)==policy.Revision
        ? JsonSerializer.Deserialize<PolicyRules>(policy.ContentJson) ?? throw new InvalidOperationException("Invalid environment policy.")
        : throw new InvalidOperationException("The environment policy hash changed.");
    public static void Validate(PolicyRules rules)
    {
        if(rules.ApprovalsRequired is <1 or >5 || rules.ApprovalExpiryMinutes is <1 or >10080 || rules.MaximumRisk is not ("Any" or "NoHigh" or "NoWarnings"))throw new InvalidOperationException("Choose 1–5 approvers, approval expiry of 1–10080 minutes, and a supported risk level.");
        if((rules.ApproverGroups ?? []).Length>20 || (rules.ApproverGroups ?? []).Any(g=>string.IsNullOrWhiteSpace(g) || g.Length>256))throw new InvalidOperationException("Declare up to 20 Windows approver groups.");
        if((rules.RequiredAssertions ?? []).Length>100 || (rules.RequiredAssertions ?? []).Any(id=>string.IsNullOrWhiteSpace(id) || id.Length>100))throw new InvalidOperationException("Declare up to 100 required assertion IDs.");
        const WorkspacePermission actions=WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve|WorkspacePermission.ManageConnections;
        if(rules.ActionGrants is { } grants && (grants.Length>200 || grants.Any(g=>g is null || g.UserId.HasValue==(g.GroupSid is not null) || g.UserId==Guid.Empty || g.GroupSid is not null && !WindowsGroupDirectory.IsSid(g.GroupSid) || g.Permissions==0 || (g.Permissions&~actions)!=0)))throw new InvalidOperationException("Environment action grants require one account or group SID and Query, Deploy, Approve or ManageConnections actions (up to 200 grants).");
        foreach(var intervals in new[]{rules.MaintenanceWindows ?? [],rules.Freezes ?? []})
            if(intervals.Length>100 || intervals.Any(i=>i is null || i.StartUtc>=i.EndUtc))throw new InvalidOperationException("Policy intervals require ordered UTC start/end times (up to 100 intervals).");
        var exceptions=rules.Exceptions ?? [];
        if(exceptions.Length>100 || exceptions.Any(e=>e is null) || exceptions.Select(e=>e.Id).Distinct(StringComparer.Ordinal).Count()!=exceptions.Length || exceptions.Any(e=>string.IsNullOrWhiteSpace(e.Id) || e.Id.Length>100 || e.ReleaseId==Guid.Empty || string.IsNullOrWhiteSpace(e.Reason) || e.Reason.Length>2000 || e.Waive is not {Length:>0 and <=3} || e.Waive.Any(w=>w is not ("Window" or "Freeze" or "Risk"))))
            throw new InvalidOperationException("Exceptions require unique IDs, a release, expiry, reason and Window, Freeze or Risk waivers. Approval and SQL checks cannot be waived.");
    }

    public static async Task<PlanPolicy[]> CaptureAsync(AppDbContext db,IEnumerable<Target> targets,Guid releaseId,DateTimeOffset now,CancellationToken ct=default)
    {
        var policies=await db.EnvironmentPolicies.AsNoTracking().ToListAsync(ct);
        return targets.Select(t=>EnvironmentKey(t.Environment)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(environment=>{
            var policy=policies.SingleOrDefault(p=>p.Environment==environment);var rules=policy is null?new PolicyRules():Read(policy);
            var exceptions=(rules.Exceptions ?? []).Where(e=>e.ReleaseId==releaseId && e.ExpiresAtUtc>now).ToArray();
            if(exceptions.Length>1)throw new InvalidOperationException("Only one active exception may match an environment and release.");
            return new PlanPolicy(environment,policy?.Revision ?? "default-v1",rules,exceptions.SingleOrDefault());
        }).ToArray();
    }
    public static string Version(PlanPolicy[] policies)=>ReleaseService.Hash(JsonSerializer.Serialize(policies));

    public static void CheckDefinitions(PlanPolicy[] policies,ReleaseAssertion[] assertions,PlanTarget[] targets,DeployMode mode)
    {
        foreach(var policy in policies) {
            if((policy.Rules.RequiredAssertions ?? []).Any(id=>!assertions.Any(a=>a.Id==id) || mode==DeployMode.DryRunCompile && assertions.Any(a=>a.Id==id && a.Phase=="Post")))throw new InvalidOperationException($"Environment '{policy.Environment}' requires its named SQL assertions to execute.");
            if(policy.Rules.RequirePrechecks && !assertions.Any(a=>a.Phase=="Pre") || policy.Rules.RequirePostchecks && (mode==DeployMode.DryRunCompile || !assertions.Any(a=>a.Phase=="Post")))
                throw new InvalidOperationException($"Environment '{policy.Environment}' requires pre/post SQL checks and an execution mode that runs them.");
            var waived=policy.Exception?.Waive.Contains("Risk")==true;
            if(!waived && targets.SelectMany(t=>t.Steps).SelectMany(s=>s.Findings.Where(f=>s.Direction!="Up" || !f.Message.StartsWith("(Down script)",StringComparison.Ordinal))).Any(f=>policy.Rules.MaximumRisk=="NoHigh" && f.Severity==LintSeverities.High || policy.Rules.MaximumRisk=="NoWarnings" && f.Severity is LintSeverities.High or LintSeverities.Warning))
                throw new InvalidOperationException($"Environment '{policy.Environment}' blocks this plan's static SQL findings.");
        }
    }

    public static void CheckTime(PlanPolicy[] policies,DateTimeOffset now)
    {
        foreach(var policy in policies) {
            var exception=policy.Exception;
            if(exception is not null && exception.ExpiresAtUtc<=now)throw new InvalidOperationException("The reviewed policy exception expired. Create a new plan and approval.");
            bool Waived(string rule)=>exception?.Waive.Contains(rule)==true;
            bool Inside(PolicyInterval interval)=>interval.StartUtc<=now && now<interval.EndUtc;
            if(!Waived("Freeze") && (policy.Rules.Freezes ?? []).Any(Inside))throw new InvalidOperationException($"Environment '{policy.Environment}' is frozen.");
            if(!Waived("Window") && policy.Rules.MaintenanceWindows is {Length:>0} windows && !windows.Any(Inside))throw new InvalidOperationException($"Environment '{policy.Environment}' is outside its maintenance window.");
        }
    }

    public static string[] CheckApprover(PlanPolicy[] policies,ClaimsPrincipal principal,Guid? actor,Guid requester)
    {
        var eligible=policies.Where(p=>(!p.Rules.IndependentApprover || actor!=requester) && (p.Rules.ApproverGroups is not {Length:>0} groups || groups.Any(group=>SqlDeploy.Api.Authorization.WindowsGroupHandler.IsMember(principal,group)))).Select(p=>p.Environment).ToArray();
        if(policies.Length>0 && eligible.Length==0)throw new UnauthorizedAccessException("Approval requires an eligible Windows group and an independent approver where configured.");
        return eligible;
    }

    public static async Task ValidateCurrentAsync(AppDbContext db,PlanDocument plan,DateTimeOffset now,bool checkTime,CancellationToken ct=default)
    {
        var ids=plan.Targets.Select(t=>t.TargetId).ToArray();var targets=await db.Targets.AsNoTracking().Where(t=>ids.Contains(t.Id)).ToListAsync(ct);
        if(targets.Count!=ids.Length)throw new InvalidOperationException("A reviewed connection is unavailable.");
        var current=await CaptureAsync(db,targets,plan.ReleaseId,now,ct);
        if(plan.Policies is null) {
            if(current.Any(p=>p.Revision!="default-v1"))throw new InvalidOperationException("Environment policy changed. Create a new plan and approval.");
        } else if(Version(current)!=plan.PolicyVersion || Version(plan.Policies)!=plan.PolicyVersion)throw new InvalidOperationException("Environment policy changed. Create a new plan and approval.");
        if(checkTime)CheckTime(plan.Policies ?? current,now);
    }

    public static async Task ValidateExecutionAsync(AppDbContext db,Deployment deployment,PlanDocument plan,DateTimeOffset now,CancellationToken ct=default)
    {
        await ValidateCurrentAsync(db,plan,now,true,ct);
        if(!DeploymentStatuses.RequiresApproval(deployment.Mode) || plan.Policies is null)return;
        var counts=await ApprovalCountsAsync(db,deployment,plan,now,ct);
        if(plan.Policies.Any(p=>counts.GetValueOrDefault(p.Environment)<p.Rules.ApprovalsRequired))throw new InvalidOperationException("Required approvals expired or their project grants were revoked. Create a new reviewed request.");
    }

    public static async Task<Dictionary<string,int>> ApprovalCountsAsync(AppDbContext db,Deployment deployment,PlanDocument plan,DateTimeOffset now,CancellationToken ct=default)
    {
        var approvals=await db.DeploymentApprovals.AsNoTracking().Where(a=>a.DeploymentId==deployment.Id && a.PlanSha256==deployment.PlanSha256 && a.PolicyVersion==plan.PolicyVersion && a.ExpiresAtUtc>now.UtcDateTime).ToListAsync(ct);
        var valid=new List<DeploymentApproval>();
        foreach(var approval in approvals) {
            var user=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==approval.UserId && !u.Disabled,ct);if(user is null)continue;
            var permissions=WorkspacePermission.All;
            if(deployment.WorkspaceId?.StartsWith("project:")==true && Guid.TryParse(deployment.WorkspaceId[8..],out var project))
                permissions=await ProjectAuthorization.PermissionsAsync(db,project,user,ct);
            else if(deployment.WorkspaceId=="legacy" && !user.LegacyAdministrator)permissions=0;
            if(permissions.HasFlag(WorkspacePermission.Approve))valid.Add(approval);
        }
        var counts=new Dictionary<string,int>();
        foreach(var policy in plan.Policies ?? []) {
            var count=0;
            foreach(var approval in valid.Where(a=>(JsonSerializer.Deserialize<string[]>(a.EnvironmentsJson) ?? []).Contains(policy.Environment))) {
                var user=await db.Users.AsNoTracking().SingleAsync(u=>u.Id==approval.UserId,ct);
                if(await ProjectAuthorization.EnvironmentAllowedAsync(db,deployment.WorkspaceId,user,policy.Environment,WorkspacePermission.Approve,ct))count++;
            }
            counts.Add(policy.Environment,count);
        }
        return counts;
    }
}
