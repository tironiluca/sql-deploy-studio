using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace SqlDeploy.Api.Services;

internal static class ErrorRedactor
{
    internal static IEnumerable<string> SecretValues(string? value)
    {
        if (string.IsNullOrEmpty(value)) yield break;
        yield return value;
        yield return Uri.EscapeDataString(value);
        yield return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        yield return Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + value));
        SqlConnectionStringBuilder? builder = null;
        try { builder = new(value); } catch (ArgumentException) { }
        if (!string.IsNullOrEmpty(builder?.Password)) yield return builder.Password;
    }

    internal static string Sanitize(string message, IEnumerable<string?>? knownSecrets = null)
    {
        foreach (var secret in (knownSecrets ?? []).SelectMany(SecretValues).Where(s => s.Length > 0).Distinct().OrderByDescending(s => s.Length))
            message = message.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        message = Regex.Replace(message, @"(?i)(https?://)[^\s/@]+@", "$1[REDACTED]@");
        message = Regex.Replace(message, @"(?i)(authorization\s*[:=]\s*)(?:basic|bearer)\s+[^\s,;]+", "$1[REDACTED]");
        message = Regex.Replace(message, "(?i)((?:password|pwd|access[ _-]?token|personalaccesstoken|token|secret|clientsecret)\\s*[:=]\\s*)(?:\"(?:\"\"|[^\"])*\"|'(?:''|[^'])*'|[^;\\s,]+)", "$1[REDACTED]");
        message = Regex.Replace(message, @"(?i)([?&](?:sig|token|access_token|code)=)[^&\s]+", "$1[REDACTED]");
        return message.Length > 1000 ? message[..1000] + " [truncated]" : message;
    }
}
