using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Authorization;

public sealed class AutomationAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,UrlEncoder encoder,IDbContextFactory<AppDbContext> factory)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync() {
        var header=Request.Headers.Authorization.ToString();if(!header.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase))return AuthenticateResult.NoResult();
        var token=header[7..];var parts=token.Split('_');
        if(parts.Length!=3 || parts[0]!="sdp" || !Guid.TryParseExact(parts[1],"N",out var id) || parts[2].Length!=64 || !parts[2].All(char.IsAsciiHexDigit))return AuthenticateResult.Fail("Invalid automation credential.");
        await using var db=await factory.CreateDbContextAsync(Context.RequestAborted);
        var identity=await db.AutomationIdentities.AsNoTracking().SingleOrDefaultAsync(i=>i.Id==id && !i.Disabled && i.ExpiresAtUtc>DateTime.UtcNow,Context.RequestAborted);
        if(identity is null || identity.TokenHash.Length!=64 || !identity.TokenHash.All(char.IsAsciiHexDigit) || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(token)),Convert.FromHexString(identity.TokenHash)))return AuthenticateResult.Fail("Invalid automation credential.");
        var user=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==identity.ServiceUserId && !u.Disabled,Context.RequestAborted);
        if(user is null || await AutomationAccess.GrantAsync(db,user,identity.WorkspaceId,Context.RequestAborted) is null)return AuthenticateResult.Fail("The automation grant is unavailable.");
        var claims=new[]{new Claim(ClaimTypes.Name,identity.Name),new Claim(ClaimTypes.NameIdentifier,identity.Id.ToString(),ClaimValueTypes.String,"automation")};
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims,AutomationAccess.Scheme)),AutomationAccess.Scheme));
    }
}
