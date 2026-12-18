using System.Text.Json;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static class RolloutTemplates
{
    public static void Validate(SaveRolloutTemplate request)
    {
        var definition=request.Definition;
        if(string.IsNullOrWhiteSpace(request.Name) || request.Name.Length>100 || definition?.Release is null || !Enum.IsDefined(definition.Mode)
            || definition.Stages is not {Length:>0 and <=100} || definition.Stages.Any(s=>s is null || string.IsNullOrWhiteSpace(s.Name) || s.Name.Length>100 || s.TargetIds is not {Length:>0 and <=100})
            || definition.Stages.SelectMany(s=>s.TargetIds).Any(id=>id==Guid.Empty)
            || definition.Stages.SelectMany(s=>s.TargetIds).Distinct().Count()!=definition.Stages.Sum(s=>s.TargetIds.Length)
            || definition.Release.Versions is not {Length:>0 and <=200} || definition.Release.Versions.Any(v=>string.IsNullOrWhiteSpace(v) || v.Length>64)
            || definition.Release.ParentReleaseId.HasValue || JsonSerializer.Serialize(definition).Length>200_000)
            throw new InvalidOperationException("Use a bounded project template with explicit versions, unique stage targets and supported mode. Parent releases are selected when starting a run.");
        var parameters=definition.Release.Parameters ?? [];
        ReleaseService.ValidateParameters(parameters);
        if((definition.Release.Dependencies ?? []).Any(d=>d is null || d.Requires is null || !definition.Release.Versions.Contains(d.Version) || d.Requires.Any(v=>!definition.Release.Versions.Contains(v) || v==d.Version)))
            throw new InvalidOperationException("Template dependencies must reference other selected versions. Frozen release ordering is checked at instantiation.");
    }
    public static RolloutDefinition Read(RolloutTemplate template)
    {
        if(Hash(template)!=template.Revision)throw new InvalidOperationException("The saved template hash changed.");
        return JsonSerializer.Deserialize<RolloutDefinition>(template.DefinitionJson) ?? throw new InvalidOperationException("Invalid rollout definition.");
    }
    public static string Hash(RolloutTemplate template)=>ReleaseService.Hash(template.Name+"\0"+template.DefinitionJson);
    public static bool Matches(RolloutDefinition definition,ReleaseDocument document) {
        var request=definition.Release;
        return (document.SelectedVersions ?? []).Order().SequenceEqual(request.Versions!.Distinct().Order())
            && JsonSerializer.Serialize(document.Parameters)==JsonSerializer.Serialize((request.Parameters ?? []).OrderBy(p=>p.Name,StringComparer.Ordinal).ToArray())
            && JsonSerializer.Serialize(document.Dependencies)==JsonSerializer.Serialize((request.Dependencies ?? []).OrderBy(d=>d.Version,StringComparer.Ordinal).ToArray())
            && JsonSerializer.Serialize(document.Assertions)==JsonSerializer.Serialize(request.Assertions ?? [])
            && JsonSerializer.Serialize(document.Prerequisites ?? [])==JsonSerializer.Serialize(request.Prerequisites ?? [])
            && JsonSerializer.Serialize(document.ExpectedSchema ?? [])==JsonSerializer.Serialize((request.ExpectedSchema ?? []).OrderBy(s=>s.Key,StringComparer.Ordinal).ToArray())
            && (document.SchemaPreconditionKeys ?? []).SequenceEqual((request.SchemaPreconditionKeys ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
    }
}
