using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record BoundSqlParameter(string Name, string Type, JsonElement Value);
public static class TypedSqlParameters
{
    public static (BoundSqlParameter[] Values, Dictionary<string, string> Identifiers) Bind(ReleaseParameter[] definitions, Dictionary<string, JsonElement>? supplied)
    {
        supplied ??= new();
        if (supplied.Keys.Any(name => !definitions.Any(d => d.Name == name))) throw new InvalidOperationException("An undeclared SQL parameter was supplied.");
        var values = new List<BoundSqlParameter>(); var identifiers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var definition in definitions) {
            if (!supplied.TryGetValue(definition.Name, out var value)) {
                if (definition.Required || definition.Identifier) throw new InvalidOperationException($"Parameter {definition.Name} is required.");
                value = JsonSerializer.SerializeToElement<object?>(null);
            }
            if (definition.Identifier) {
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 128 } identifier || identifier.Contains('\0'))
                    throw new InvalidOperationException($"Identifier {definition.Name} must be one SQL identifier of 1 to 128 characters.");
                identifiers.Add(definition.Name, identifier);
            } else {
                var parameter = new BoundSqlParameter(definition.Name, definition.Type, value.Clone());
                try { Validate(parameter); } catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException) {
                    throw new InvalidOperationException($"Parameter {definition.Name} is not a valid {definition.Type}." + Hint(definition.Type));
                }
                values.Add(parameter);
            }
        }
        return (values.ToArray(), identifiers);
    }

    // Converts a value that was accepted before. A plan or clone job from an earlier version can
    // hold a form that Validate refuses; it keeps its meaning, so that it can still be rolled back.
    public static SqlParameter Create(BoundSqlParameter parameter)
    {
        if (!Regex.IsMatch(parameter.Name, "^[A-Za-z_][A-Za-z0-9_]{0,127}$") || !ReleaseService.ParameterTypes.Contains(parameter.Type))
            throw new InvalidOperationException("Invalid SQL parameter definition.");
        var type = Enum.Parse<SqlDbType>(parameter.Type);
        object value = DBNull.Value;
        if (parameter.Value.ValueKind != JsonValueKind.Null) {
            var text = parameter.Value.ValueKind == JsonValueKind.String ? parameter.Value.GetString()! : parameter.Value.GetRawText();
            value = type switch {
                SqlDbType.Int => int.Parse(text, CultureInfo.InvariantCulture),
                SqlDbType.BigInt => long.Parse(text, CultureInfo.InvariantCulture),
                SqlDbType.Decimal => decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture),
                SqlDbType.Bit => bool.Parse(text),
                SqlDbType.UniqueIdentifier => Guid.Parse(text),
                SqlDbType.DateTime2 => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                SqlDbType.NVarChar when parameter.Value.ValueKind == JsonValueKind.String && text.Length <= 4000 => text,
                _ => throw new InvalidOperationException("Invalid parameter value.")
            };
        }
        return new SqlParameter("@" + parameter.Name, type) { Value = value, Size = type == SqlDbType.NVarChar ? 4000 : 0 };
    }

    // For every value on its way in. What a person enters and approves must be what the database
    // receives, so nothing ambiguous is guessed: "1,5" is not 15, and "03/04/2026" is neither
    // March nor April.
    public static void Validate(BoundSqlParameter parameter)
    {
        Create(parameter);
        if (parameter.Value.ValueKind == JsonValueKind.Null) return;
        var text = parameter.Value.ValueKind == JsonValueKind.String ? parameter.Value.GetString()! : parameter.Value.GetRawText();
        if (parameter.Type == "Decimal") RequireExactDecimal(text);
        if (parameter.Type == "DateTime2") RequireExactDateTime(text);
    }

    private static void RequireExactDecimal(string text)
    {
        var value = decimal.Parse(text, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        // .NET rounds digits that do not fit instead of refusing them.
        if (Digits(text) != Digits(value.ToString(CultureInfo.InvariantCulture))) throw new OverflowException();

        static (string, string) Digits(string number)
        {
            var parts = number.Trim().TrimStart('+', '-').Split('.');
            return (parts[0].TrimStart('0'), parts.Length > 1 ? parts[1].TrimEnd('0') : "");
        }
    }

    private static readonly string[] DateTimeFormats = ["yyyy-MM-dd", .. new[] { "'T'", " " }.SelectMany(separator =>
        new[] { "HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF" }.Select(time => "yyyy-MM-dd" + separator + time))];

    // DateTime2 has no offset. Another offset than Z would be converted to the time zone of this server.
    private static void RequireExactDateTime(string text)
    {
        text = text.Trim();
        DateTime.ParseExact(text.EndsWith('Z') && text.Contains(':') ? text[..^1] : text, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None);
    }

    private static string Hint(string type) => type switch
    {
        "Decimal" => " Use a point as the decimal separator and no thousands separators, for example 1234.5, with at most 28 significant digits.",
        "DateTime2" => " Use an ISO date and time without an offset, for example 2026-12-31T23:59:00.",
        "Bit" => " Use true or false.",
        "NVarChar" => " Use text of at most 4000 characters.",
        _ => ""
    };

    public static string RenderIdentifiers(string sql, IReadOnlyDictionary<string, string> identifiers)
    {
        var resolved = Regex.Replace(sql, @"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}", match =>
            identifiers.TryGetValue(match.Groups[1].Value, out var identifier) ? "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]"
                : throw new InvalidOperationException($"Unresolved identifier {match.Groups[1].Value}."));
        if (resolved.Contains("{{", StringComparison.Ordinal) || resolved.Contains("}}", StringComparison.Ordinal)) throw new InvalidOperationException("SQL contains an unresolved placeholder.");
        return resolved;
    }
}
