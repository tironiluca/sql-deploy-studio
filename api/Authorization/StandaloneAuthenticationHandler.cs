using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace SqlDeploy.Api.Authorization;

internal sealed class StandaloneSession
{
    public const string Scheme = "Standalone";
    public const string Header = "X-SqlDeploy-Local-Session";

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public bool Matches(string? candidate) => candidate?.Length == Token.Length
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), Encoding.UTF8.GetBytes(Token));

    public static bool IsOwner(ClaimsPrincipal principal) => principal.Identity?.AuthenticationType == Scheme;
}

internal sealed class StandaloneAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    StandaloneSession session) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(StandaloneSession.Header, out var supplied))
            return Task.FromResult(AuthenticateResult.NoResult());
        if (supplied.Count != 1 || !session.Matches(supplied[0]))
            return Task.FromResult(AuthenticateResult.Fail("The local session is invalid. Open the link from the running app."));

        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.Name, Environment.UserName),
            new Claim(ClaimTypes.NameIdentifier, "owner", ClaimValueTypes.String, "sql-deploy-local")
        ], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Response.WriteAsJsonAsync(new { message = "Open the private session link from the SQL Deploy Studio console." });
    }
}
