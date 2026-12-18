using System.Text.Json;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Models;

public sealed class RolloutTemplate : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public string Name {get;set;}="";
    public string Revision {get;set;}="";
    public string DefinitionJson {get;set;}="{}";
    public Guid? UpdatedByUserId {get;set;}
    public DateTime UpdatedAtUtc {get;set;}=DateTime.UtcNow;
}
public sealed record TemplateStage(string Name,Guid[] TargetIds);
public sealed record RolloutDefinition(FreezeReleaseRequest Release,DeployMode Mode,TemplateStage[] Stages,string? ToVersion=null,RolloutSettings? Rollout=null);
public sealed record SaveRolloutTemplate(string Name,RolloutDefinition Definition,string? Revision=null);
public sealed record StartRolloutTemplate(string Revision,Dictionary<string,JsonElement>? Parameters=null,Dictionary<Guid,Guid>? ProfileSelections=null,Guid? ReleaseId=null);
