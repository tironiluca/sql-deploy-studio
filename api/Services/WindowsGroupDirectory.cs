using System.DirectoryServices.AccountManagement;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public interface IWindowsGroupDirectory
{
    Task<IReadOnlySet<string>> GroupsAsync(AppUser user,CancellationToken ct=default);
    Task<string> ResolveGroupSidAsync(string group,CancellationToken ct=default);
}

// The app's Windows service identity reads AD. No directory passwords are
// accepted or saved. Native directory calls cannot be cancelled, so admission
// is bounded and callers have a deadline even when a domain is unavailable.
public sealed class WindowsGroupDirectory : IWindowsGroupDirectory,IDisposable
{
    private readonly string? domain;
    private readonly TimeSpan lifetime,deadline;
    private readonly MemoryCache cache=new(new MemoryCacheOptions {SizeLimit=2048});
    private readonly SemaphoreSlim slots=new(4);
    private readonly object cacheGate=new();
    private readonly Func<AppUser,IReadOnlySet<string>>? readOverride;
    internal static IWindowsGroupDirectory Default {get;}=new WindowsGroupDirectory();
    public WindowsGroupDirectory(IConfiguration? configuration=null) {
        domain=configuration?["Authorization:DirectoryDomain"];
        lifetime=TimeSpan.FromSeconds(Math.Clamp(configuration?.GetValue("Authorization:GroupCacheSeconds",5) ?? 5,0,30));
        deadline=TimeSpan.FromSeconds(Math.Clamp(configuration?.GetValue("Authorization:DirectoryTimeoutSeconds",15) ?? 15,1,60));
    }
    internal WindowsGroupDirectory(IConfiguration configuration,Func<AppUser,IReadOnlySet<string>> read) : this(configuration){readOverride=read;}
    internal static bool IsSid(string? value) {
        if(value is not {Length:>0 and <=184} || !Regex.IsMatch(value,@"^S-1-[0-9]+(?:-[0-9]+){1,15}$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))return false;
        var parts=value.Split('-');return ulong.TryParse(parts[2],out var authority) && authority<=281474976710655UL && parts.Skip(3).All(part=>uint.TryParse(part,out _));
    }
    public async Task<IReadOnlySet<string>> GroupsAsync(AppUser user,CancellationToken ct=default)
    {
        Lazy<Task<IReadOnlySet<string>>> pending;
        lock(cacheGate) {
            if(!cache.TryGetValue(user.IdentityKey,out pending!)) {
                pending=new(()=>Observe(BoundedAsync(()=>ReadGroups(user))));
                if(lifetime>TimeSpan.Zero)cache.Set(user.IdentityKey,pending,new MemoryCacheEntryOptions {AbsoluteExpirationRelativeToNow=lifetime,Size=1});
            }
        }
        try {return await pending.Value.WaitAsync(deadline,ct);}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception){throw new UnauthorizedAccessException("Windows group membership could not be verified. Check directory access or retry after the configured cache interval.");}
    }
    public async Task<string> ResolveGroupSidAsync(string group,CancellationToken ct=default)
    {
        if(IsSid(group))return group.ToUpperInvariant();
        try{return await Observe(BoundedAsync(()=>ResolveSid(group))).WaitAsync(deadline,ct);}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception){throw new InvalidOperationException("The Windows group could not be resolved. Use a valid security-group SID or check domain access.");}
    }
    private async Task<T> BoundedAsync<T>(Func<T> read) {
        using var admission=new CancellationTokenSource(deadline);await slots.WaitAsync(admission.Token);
        try{return await Task.Run(read);}finally{slots.Release();}
    }
    private static Task<T> Observe<T>(Task<T> task) {
        _=task.ContinueWith(failed=>{_=failed.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
        return task;
    }
    private IReadOnlySet<string> ReadGroups(AppUser user) {
        if(readOverride is not null)return readOverride(user);
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        return ReadWindowsGroups(user);
    }
    [SupportedOSPlatform("windows")]
    private IReadOnlySet<string> ReadWindowsGroups(AppUser user) {
        var name=user.IdentityKey.StartsWith("windows:",StringComparison.Ordinal)?user.IdentityKey[8..]:user.DisplayName;
        var parts=name.Split('\\',2);var directoryDomain=string.IsNullOrWhiteSpace(domain)?parts.Length==2?parts[0]:null:domain;
        using var context=new PrincipalContext(ContextType.Domain,directoryDomain);
        using var principal=user.IdentityKey.StartsWith("sid:",StringComparison.Ordinal)?UserPrincipal.FindByIdentity(context,IdentityType.Sid,user.IdentityKey[4..])
            :user.IdentityKey.StartsWith("windows:",StringComparison.Ordinal)?UserPrincipal.FindByIdentity(context,IdentityType.SamAccountName,parts[^1]):null;
        if(principal is null || principal.Enabled!=true)throw new UnauthorizedAccessException();
        using var groups=principal.GetAuthorizationGroups();var result=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var group in groups)using(group){if(group.Sid is {} sid)result.Add(sid.Value);}
        return result;
    }
    private static string ResolveSid(string group) {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
        return new NTAccount(group).Translate(typeof(SecurityIdentifier)).Value;
    }
    public void Dispose()=>cache.Dispose();
}
