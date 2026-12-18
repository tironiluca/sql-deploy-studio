using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Tests;

internal sealed class MutableWindowsGroups : IWindowsGroupDirectory
{
    public Dictionary<string,HashSet<string>> Memberships {get;}=new(StringComparer.OrdinalIgnoreCase);
    public bool Unavailable {get;set;}
    public Task<IReadOnlySet<string>> GroupsAsync(AppUser user,CancellationToken ct=default) {
        ct.ThrowIfCancellationRequested();if(Unavailable)throw new UnauthorizedAccessException("Directory unavailable");
        return Task.FromResult<IReadOnlySet<string>>(Memberships.GetValueOrDefault(user.DisplayName) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }
    public Task<string> ResolveGroupSidAsync(string group,CancellationToken ct=default)=>Task.FromResult(WindowsGroupDirectory.IsSid(group)?group.ToUpperInvariant():"S-1-5-21-111-222-333-1001");
}
