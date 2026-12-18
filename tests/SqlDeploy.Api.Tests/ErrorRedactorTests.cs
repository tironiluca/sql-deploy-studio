using System.Text;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ErrorRedactorTests
{
    [Fact]
    public async Task GitStderrRedactsEchoedBasicHeaderAndRawToken()
    {
        using var folder = new TempFolder();
        const string token = "dummy-polling-token";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GitProcess.RunAsync(null, folder.Path,
            ["-c", "alias.fail=!printf '%s\\n' \"$GIT_CONFIG_VALUE_0\" 'dummy-polling-token' >&2; exit 1", "fail"],
            GitProcess.BasicAuthEnv(token), CancellationToken.None));
        Assert.DoesNotContain(token, error.Message);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token)), error.Message);
        Assert.Contains("[REDACTED]", error.Message);
    }

    [Fact]
    public void RedactsRawEncodedAndQuotedSecretsBeforeTruncation()
    {
        const string token = "test-token:/with characters";
        const string connection = "Server=host;Database=app;Password=\"quoted; password\";User Id=login";
        var message = $"{token} {Uri.EscapeDataString(token)} {Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token))} {connection} quoted; password Authorization: Bearer abc123 https://login:pass@host/repo?token=abcdef Password='new; secret'";
        var safe = ErrorRedactor.Sanitize(message, [token, connection]);
        foreach (var secret in new[] { token, Uri.EscapeDataString(token), "quoted; password", "abc123", "login:pass", "abcdef", "new; secret" }) Assert.DoesNotContain(secret, safe);
        Assert.Contains("[REDACTED]", safe);
        Assert.DoesNotContain(token, ErrorRedactor.Sanitize(new string('x', 990) + token, [token]));
    }
}
