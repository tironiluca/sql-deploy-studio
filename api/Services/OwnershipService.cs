using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class OwnershipService(IDbContextFactory<AppDbContext> factory)
{
    private static readonly string[] Outstanding = ["PendingApproval","Blocked","Scheduled","Queued","Running","Observing","AwaitingRelease","NeedsReconciliation","PartiallyApplied","RollbackFailed"];
    private sealed record Inventory(Target[] Targets, SavedQuery[] Queries, SchemaSnapshot[] Snapshots, ConnectionProfile[] Profiles,
        RepositoryCredential[] Repositories, SchemaPollingTask[] Tasks, Deployment[] Deployments, ProjectMembership[] Memberships,
        AutomationIdentity[] Identities,CloneJob[] Clones,string[] Blockers, string[] Warnings, string Fingerprint);

    public async Task<OwnershipImpact> PreviewAsync(WorkspaceAccess access, OwnershipRequest request)
    {
        await using var db = await factory.CreateDbContextAsync();
        var inventory = await InspectAsync(db, access, request);
        var review = new OwnershipReview { WorkspaceId=access.WorkspaceId, ActorUserId=access.UserId,
            RequestJson=JsonSerializer.Serialize(request), Fingerprint=inventory.Fingerprint };
        db.OwnershipReviews.Add(review);
        db.AuditEvents.Add(new() {WorkspaceId=access.WorkspaceId,ActorUserId=access.UserId,Action="ReviewOwnership"+request.Action,ResourceType="OwnershipReview",ResourceId=review.Id.ToString()});
        await db.SaveChangesAsync();
        return new(review.Id,review.Fingerprint,review.ExpiresAtUtc,new() {
            ["connections"]=inventory.Targets.Length,["savedQueries"]=inventory.Queries.Length,["snapshots"]=inventory.Snapshots.Length,
            ["credentialProfiles"]=inventory.Profiles.Length,["repositoryCredentials"]=inventory.Repositories.Length,
            ["gitSyncTasks"]=inventory.Tasks.Length,["outstandingDeployments"]=inventory.Deployments.Length,["memberships"]=inventory.Memberships.Length
            ,["serviceIdentities"]=inventory.Identities.Length,["sandboxJobs"]=inventory.Clones.Length
        },inventory.Blockers,inventory.Warnings);
    }

    public async Task ApplyAsync(WorkspaceAccess access, Guid id, string fingerprint, string? expectedAction=null, Guid? expectedUserId=null)
    {
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var review=await db.OwnershipReviews.SingleOrDefaultAsync(r=>r.Id==id && r.WorkspaceId==access.WorkspaceId && r.ActorUserId==access.UserId)
            ?? throw new UnauthorizedAccessException("The ownership review is unavailable.");
        var request=JsonSerializer.Deserialize<OwnershipRequest>(review.RequestJson)!;
        if(expectedAction is not null && (request.Action!=expectedAction || request.UserId!=expectedUserId))throw new InvalidOperationException("Review the requested account action first.");
        if(review.AppliedAtUtc.HasValue) return;
        if(review.ExpiresAtUtc<=DateTime.UtcNow || review.Fingerprint!=fingerprint) throw new InvalidOperationException("The ownership review expired or changed. Review again.");
        var inventory=await InspectAsync(db,access,request);
        if(inventory.Fingerprint!=review.Fingerprint)throw new InvalidOperationException("Affected resources or jobs changed. Review again.");
        if(inventory.Blockers.Length>0)throw new InvalidOperationException(string.Join(" ",inventory.Blockers));
        var now=DateTime.UtcNow;
        if(request.Action=="Transfer") {
            foreach(var target in inventory.Targets){target.WorkspaceId=request.DestinationWorkspace;target.Revision=Guid.NewGuid().ToString("N");}
            foreach(var query in inventory.Queries){query.WorkspaceId=request.DestinationWorkspace;query.Revision=Guid.NewGuid().ToString("N");}
            foreach(var snapshot in inventory.Snapshots)snapshot.WorkspaceId=request.DestinationWorkspace;
            foreach(var profile in inventory.Profiles)profile.WorkspaceId=request.DestinationWorkspace;
            foreach(var task in inventory.Tasks){task.WorkspaceId=request.DestinationWorkspace;task.ActorUserId=access.UserId;task.Enabled=false;task.ProfileBindingsJson="[]";task.RepositoryCredentialId=null;task.UpdatedAtUtc=now;}
            db.AuditEvents.Add(new(){WorkspaceId=request.DestinationWorkspace,ActorUserId=access.UserId,Action="ReceiveOwnershipTransfer",ResourceType="OwnershipReview",ResourceId=id.ToString()});
        } else {
            if(request.Action=="OffboardUser") (await db.Users.SingleAsync(u=>u.Id==request.UserId)).Disabled=true;
            else {
                var project=Guid.Parse(access.WorkspaceId[8..]);
                if(request.SuccessorUserId.HasValue) {
                    var successor=await db.ProjectMemberships.SingleAsync(m=>m.ProjectId==project && m.UserId==request.SuccessorUserId);
                    successor.Permissions=WorkspacePermission.All;
                }
                var member=inventory.Memberships.Single(m=>m.ProjectId==project && m.UserId==request.UserId);
                db.ProjectMemberships.Remove(member);
            }
            foreach(var task in inventory.Tasks){task.Enabled=false;task.UpdatedAtUtc=now;}
            foreach(var clone in inventory.Clones.Where(j=>j.Status is "Queued" or "Running")){clone.CancellationRequestedAtUtc=now;if(clone.Status=="Queued"){clone.Status="Quarantined";clone.Phase="Account access revoked before copy; cleanup required";}}
            foreach(var deployment in inventory.Deployments) {
                if(deployment.Status=="Running") {deployment.CancellationRequestedAtUtc=now;deployment.CancellationRequestedBy=access.UserId.ToString();}
                else if(deployment.Status is "PendingApproval" or "Blocked" or "Scheduled" or "Queued" or "Observing" or "AwaitingRelease") {
                    deployment.Status="Cancelled";deployment.CancelledAt=now;deployment.CancelledBy=access.UserId.ToString();deployment.CancelReason="Reviewed account offboarding or membership removal.";
                }
            }
        }
        foreach(var profile in inventory.Profiles){profile.Disabled=true;profile.AllowBackgroundUse=false;profile.Revision=Guid.NewGuid().ToString("N");}
        foreach(var repository in inventory.Repositories){repository.Disabled=true;repository.AllowBackgroundUse=false;repository.Revision=Guid.NewGuid().ToString("N");}
        foreach(var identity in inventory.Identities){identity.Disabled=true;identity.Revision=Guid.NewGuid().ToString("N");}
        review.AppliedAtUtc=now;
        db.AuditEvents.Add(new(){WorkspaceId=access.WorkspaceId,ActorUserId=access.UserId,Action="ApplyOwnership"+request.Action,ResourceType="OwnershipReview",ResourceId=id.ToString()});
        await db.SaveChangesAsync();await tx.CommitAsync();
    }

    private static async Task<Inventory> InspectAsync(AppDbContext db,WorkspaceAccess access,OwnershipRequest request)
    {
        var actor=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==access.UserId && !u.Disabled) ?? throw new UnauthorizedAccessException();
        var source=access.WorkspaceId;
        var permission=source=="user:"+access.UserId?WorkspacePermission.All:
            source.StartsWith("project:")?await ProjectAuthorization.PermissionsAsync(db,Guid.Parse(source[8..]),actor):0;
        if(request.Action is not ("Transfer" or "RemoveMember" or "OffboardUser"))throw new InvalidOperationException("Choose Transfer, RemoveMember or OffboardUser.");
        Target[] targets=[];SavedQuery[] queries=[];SchemaSnapshot[] snapshots=[];ConnectionProfile[] profiles=[];RepositoryCredential[] repositories=[];
        SchemaPollingTask[] tasks=[];Deployment[] deployments=[];ProjectMembership[] memberships=[];
        AutomationIdentity[] identities=[];CloneJob[] clones=[];
        var blockers=new List<string>();var warnings=new List<string>();
        if(request.Action=="Transfer") {
            if(permission!=WorkspacePermission.All)throw new UnauthorizedAccessException("Workspace administration is required to transfer ownership.");
            var destination=request.DestinationWorkspace ?? "";
            if(destination==source)throw new InvalidOperationException("Choose another workspace.");
            if(destination.StartsWith("user:") && Guid.TryParse(destination[5..],out var owner)) {
                if(!await db.Users.AnyAsync(u=>u.Id==owner && !u.Disabled))throw new InvalidOperationException("Choose an active owner who has signed in.");
            } else if(destination.StartsWith("project:") && Guid.TryParse(destination[8..],out var project)) {
                if(!await db.Projects.AnyAsync(p=>p.Id==project) || await ProjectAuthorization.PermissionsAsync(db,project,actor)!=WorkspacePermission.All)throw new UnauthorizedAccessException("Administer both projects to transfer resources.");
            } else throw new InvalidOperationException("Choose an existing user or project workspace.");
            var targetIds=(request.TargetIds ?? []).Distinct().Order().ToArray();var queryIds=(request.QueryIds ?? []).Distinct().Order().ToArray();var snapshotIds=(request.SnapshotIds ?? []).Distinct().Order().ToArray();
            if(targetIds.Length+queryIds.Length+snapshotIds.Length is 0 or >100)throw new InvalidOperationException("Select 1 to 100 connections, queries or snapshots.");
            targets=await db.Targets.Where(t=>t.WorkspaceId==source && targetIds.Contains(t.Id)).OrderBy(t=>t.Id).ToArrayAsync();
            queries=await db.SavedQueries.Where(q=>q.WorkspaceId==source && queryIds.Contains(q.Id)).OrderBy(q=>q.Id).ToArrayAsync();
            snapshots=await db.SchemaSnapshots.Where(s=>s.WorkspaceId==source && snapshotIds.Contains(s.Id)).OrderBy(s=>s.Id).ToArrayAsync();
            if(targets.Length!=targetIds.Length || queries.Length!=queryIds.Length || snapshots.Length!=snapshotIds.Length)throw new UnauthorizedAccessException("A selected resource is unavailable in this workspace.");
            foreach(var environment in targets.Select(t=>t.Environment).Concat(snapshots.Select(s=>s.SourceEnvironment ?? s.Environment)).Distinct())
                if(!await ProjectAuthorization.EnvironmentAllowedAsync(db,source,actor,environment,WorkspacePermission.ManageConnections) || !await ProjectAuthorization.EnvironmentAllowedAsync(db,destination,actor,environment,WorkspacePermission.ManageConnections))throw new UnauthorizedAccessException("Environment management is required in both workspaces.");
            profiles=await db.ConnectionProfiles.Where(p=>targetIds.Contains(p.TargetId)).OrderBy(p=>p.Id).ToArrayAsync();
            tasks=await db.SchemaPollingTasks.Where(t=>t.WorkspaceId==source && targetIds.Contains(t.TargetId)).OrderBy(t=>t.Id).ToArrayAsync();
            deployments=(await db.Deployments.Where(d=>d.WorkspaceId==source && Outstanding.Contains(d.Status)).OrderBy(d=>d.Id).ToArrayAsync()).Where(d=>d.TargetIds.Intersect(targetIds).Any() && (d.Status is not ("PartiallyApplied" or "RollbackFailed") || d.ReconciledAtUtc==null)).ToArray();
            if(deployments.Length>0)blockers.Add("Finish or cancel outstanding deployments and reconcile incomplete executions before transfer.");
            var taskIds=tasks.Select(t=>t.Id).ToArray();
            if(await db.DriftPolicies.AnyAsync(p=>snapshotIds.Contains(p.BaselineSnapshotId)) || await db.DriftObservations.AnyAsync(o=>snapshotIds.Contains(o.BaselineSnapshotId)))blockers.Add("Drift baseline snapshots are retained by policies or evidence and cannot be transferred independently.");
            var connectionIds=targets.Select(t=>t.Id).ToArray();
            if((await db.DriftPolicies.AsNoTracking().Where(p=>p.Enabled && p.WorkspaceId==source).ToArrayAsync()).Any(p=>DriftPolicies.Read(p).TargetIds.Intersect(connectionIds).Any()))blockers.Add("Update or disable drift policies before transferring their connections.");
            if(await db.CloneJobs.AnyAsync(j=>j.ActiveDestinationKey!=null && (connectionIds.Contains(j.DestinationTargetId) || (j.Status=="Queued" || j.Status=="Running") && connectionIds.Contains(j.SourceTargetId))))blockers.Add("Finish sandbox work and cleanup before transferring its connections.");
            if(await db.SchemaPollingRuns.AnyAsync(r=>taskIds.Contains(r.TaskId) && (r.Status=="Capturing" || r.Status=="Publishing" || r.Status=="Pending" || r.CaptureJson!=null)))blockers.Add("Finish active or pending Git publishing before transfer.");
            warnings.Add("Transferred credential profiles are disabled and background grants are revoked. Configure authorized credentials in the destination. Git Sync tasks arrive paused and require new bindings. Deployment history and audit records stay in their original workspace.");
        } else {
            if(!request.UserId.HasValue)throw new InvalidOperationException("Choose a user.");
            var user=await db.Users.SingleOrDefaultAsync(u=>u.Id==request.UserId) ?? throw new InvalidOperationException("The user is unavailable.");
            var offboard=request.Action=="OffboardUser";
            if(offboard ? !access.IsAdministrator || user.Id==access.UserId : !source.StartsWith("project:") || !permission.HasFlag(WorkspacePermission.ManageMembers))throw new UnauthorizedAccessException("This account action is not permitted.");
            var project=offboard?(Guid?)null:Guid.Parse(source[8..]);
            identities=await db.AutomationIdentities.IgnoreQueryFilters().Where(i=>(i.OwnerUserId==user.Id || i.ServiceUserId==user.Id) && (offboard || i.WorkspaceId==source)).OrderBy(i=>i.Id).ToArrayAsync();
            var actors=identities.Select(i=>i.ServiceUserId).Append(user.Id).Distinct().ToArray();
            clones=await db.CloneJobs.Where(j=>actors.Contains(j.ActorUserId) && j.ActiveDestinationKey!=null && (offboard || j.WorkspaceId==source)).OrderBy(j=>j.Id).ToArrayAsync();
            memberships=await db.ProjectMemberships.Where(m=>m.UserId==user.Id && (offboard || m.ProjectId==project)).OrderBy(m=>m.ProjectId).ToArrayAsync();
            if(!offboard && memberships.Length==0)throw new InvalidOperationException("The direct project membership is unavailable.");
            foreach(var member in memberships.Where(m=>m.Permissions.HasFlag(WorkspacePermission.ManageMembers))) {
                var others=await (from m in db.ProjectMemberships join u in db.Users on m.UserId equals u.Id where m.ProjectId==member.ProjectId && m.UserId!=user.Id && !u.Disabled && !u.IdentityKey.StartsWith("automation:") && (m.Permissions&WorkspacePermission.ManageMembers)!=0 select m).CountAsync();
                var successor=!offboard && request.SuccessorUserId.HasValue && request.SuccessorUserId!=user.Id && await db.ProjectMemberships.AnyAsync(m=>m.ProjectId==member.ProjectId && m.UserId==request.SuccessorUserId) && await db.Users.AnyAsync(u=>u.Id==request.SuccessorUserId && !u.Disabled && !u.IdentityKey.StartsWith("automation:"));
                if(others==0 && !successor)blockers.Add("Assign another active direct project administrator before removing the last administrator.");
            }
            if(!offboard && request.SuccessorUserId.HasValue && (request.SuccessorUserId==user.Id || !await db.ProjectMemberships.AnyAsync(m=>m.ProjectId==project && m.UserId==request.SuccessorUserId) || !await db.Users.AnyAsync(u=>u.Id==request.SuccessorUserId && !u.Disabled && !u.IdentityKey.StartsWith("automation:"))))throw new InvalidOperationException("The successor must be another active human project member.");
            profiles=await db.ConnectionProfiles.Where(p=>p.OwnerUserId!=null && actors.Contains(p.OwnerUserId.Value) && (offboard || p.WorkspaceId==source)).OrderBy(p=>p.Id).ToArrayAsync();
            repositories=await db.RepositoryCredentials.Where(p=>p.OwnerUserId!=null && actors.Contains(p.OwnerUserId.Value) && (offboard || p.WorkspaceId==source)).OrderBy(p=>p.Id).ToArrayAsync();
            tasks=await db.SchemaPollingTasks.Where(t=>t.ActorUserId!=null && actors.Contains(t.ActorUserId.Value) && (offboard || t.WorkspaceId==source)).OrderBy(t=>t.Id).ToArrayAsync();
            deployments=await db.Deployments.Where(d=>d.ActorUserId!=null && actors.Contains(d.ActorUserId.Value) && Outstanding.Contains(d.Status) && (offboard || d.WorkspaceId==source)).OrderBy(d=>d.Id).ToArrayAsync();
            if(offboard) {
                var personal="user:"+user.Id;
                targets=await db.Targets.Where(t=>t.WorkspaceId==personal).OrderBy(t=>t.Id).ToArrayAsync();
                queries=await db.SavedQueries.Where(q=>q.WorkspaceId==personal).OrderBy(q=>q.Id).ToArrayAsync();
                snapshots=await db.SchemaSnapshots.Where(s=>s.WorkspaceId==personal).OrderBy(s=>s.Id).ToArrayAsync();
            }
            warnings.Add("Personal resources and historical records are retained. Owned service identities are disabled. Pending human and delegated deployments are cancelled, running deployments and sandbox copies receive a cancellation request, owned credentials are disabled and Git Sync schedules are paused. Existing sandboxes retain their expiry; an active administrator may need to rebind cleanup credentials.");
            if(!offboard)warnings.Add("Windows group memberships can still grant project access. Remove those directory grants separately when revoking all access.");
        }
        // Only metadata enters the review fingerprint or response. Never expose SQL or credential ciphertext.
        var fingerprint=ReleaseService.Hash(JsonSerializer.Serialize(new {
            request,actor.Disabled,Targets=targets.Select(t=>new{t.Id,t.Revision}),Queries=queries.Select(q=>new{q.Id,q.Revision}),Snapshots=snapshots.Select(s=>new{s.Id,s.CreatedAt}),
            Profiles=profiles.Select(p=>new{p.Id,p.Revision}),Repositories=repositories.Select(p=>new{p.Id,p.Revision}),Tasks=tasks.Select(t=>new{t.Id,t.Enabled,t.UpdatedAtUtc,t.ProfileBindingsJson,t.RepositoryCredentialId}),
            Deployments=deployments.Select(d=>new{d.Id,d.Status,d.ReconciledAtUtc,d.CancellationRequestedAtUtc}),Memberships=memberships.Select(m=>new{m.ProjectId,m.UserId,m.Permissions}),Identities=identities.Select(i=>new{i.Id,i.Revision}),Clones=clones.Select(j=>new{j.Id,j.Status,j.CancellationRequestedAtUtc,j.CleanupRequestedAtUtc}),Blockers=blockers
        }));
        return new(targets,queries,snapshots,profiles,repositories,tasks,deployments,memberships,identities,clones,blockers.ToArray(),warnings.ToArray(),fingerprint);
    }
}
