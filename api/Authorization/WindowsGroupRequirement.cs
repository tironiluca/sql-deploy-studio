using System.Security.Principal;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;

namespace SqlDeploy.Api.Authorization;

// Negotiate/IIS can expose AD groups as a Windows access token, role claims,
// or raw group-SID claims, depending on the host. The handler recognizes each
// representation rather than assuming one identity implementation.
public sealed class WindowsGroupRequirement : IAuthorizationRequirement
{
    public string GroupName { get; }

    public WindowsGroupRequirement(string groupName)
    {
        GroupName = groupName;
    }
}

public sealed class WindowsGroupHandler : AuthorizationHandler<WindowsGroupRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, WindowsGroupRequirement requirement)
    {
        if(IsMember(context.User,requirement.GroupName))context.Succeed(requirement);
        return Task.CompletedTask;
    }

    internal static bool IsMember(ClaimsPrincipal user,string group)
    {
        if(user.Identity?.AuthenticationType==Services.AutomationAccess.Scheme || StandaloneSession.IsOwner(user) || BrowserSignIn.IsBrowser(user))return false;
        if(user.IsInRole(group) || user.Claims.Any(claim=>claim.Type==ClaimTypes.Role && string.Equals(claim.Value,group,StringComparison.OrdinalIgnoreCase)))return true;
        var sid=group.StartsWith("S-1-",StringComparison.OrdinalIgnoreCase)?group:null;
        if(OperatingSystem.IsWindows()) {
            try {
                var identity=GetAuthenticatedWindowsIdentity(user);
                if(identity is not null && (sid is null?new WindowsPrincipal(identity).IsInRole(group):new WindowsPrincipal(identity).IsInRole(new SecurityIdentifier(sid))))return true;
                sid ??= new NTAccount(group).Translate(typeof(SecurityIdentifier)).Value;
            }
            catch(Exception ex) when(ex is IdentityNotMappedException or System.Security.SecurityException or System.ComponentModel.Win32Exception or ArgumentException){return false;}
        }
        return sid is not null && user.Claims.Any(claim=>(claim.Type==ClaimTypes.GroupSid || claim.Type.EndsWith("/groupsid",StringComparison.OrdinalIgnoreCase)) && string.Equals(claim.Value,sid,StringComparison.OrdinalIgnoreCase));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static WindowsIdentity? GetAuthenticatedWindowsIdentity(ClaimsPrincipal user) =>
        user.Identities.OfType<WindowsIdentity>().FirstOrDefault(identity => identity.IsAuthenticated);
}
