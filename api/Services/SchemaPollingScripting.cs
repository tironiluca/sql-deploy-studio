using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Git exports have their own presentation choices. Compare/clone/snapshots
// continue to retain constraint names and complete catalog definitions.
internal static class SchemaPollingScripting
{
    private static readonly Regex Tokens = new(@"--[^\r\n]*|/\*[\s\S]*?\*/|'(?:[^']|'')*'|\[(?:[^\]]|\]\])*\]|""(?:[^""]|"""")*""|[\w]+|[^\s]", RegexOptions.Compiled);
    private static Match[] SqlTokens(string sql) => Tokens.Matches(sql).Where(token => !token.Value.StartsWith("--") && !token.Value.StartsWith("/*")).ToArray();

    internal static SchemaSnapshotObject Prepare(SchemaSnapshotObject item, SchemaPollingOptions options)
    {
        if (item.Engine is not (null or DatabaseEngines.SqlServer)) return item;
        if (item.Type is not ("Table" or "TableType") || item.Columns is null) return item;
        if (item.Type == "Table" && (item.Keys is null || item.Checks is null || item.ForeignKeys is null || item.Indexes is null)) return item;
        var columns = item.Columns.Select(column =>
        {
            var sql = RewriteColumn(column.Definition, options);
            return column with { Definition = sql, DefaultConstraintName = options.IgnoreDefaultConstraintNames ? null : column.DefaultConstraintName };
        }).ToArray();
        string script, definition;
        if (item.Type == "Table")
        {
            var parts = new SchemaCompareService.TableParts(columns.ToList(), item.Keys!.ToList(), item.Checks!.ToList(), item.ForeignKeys!.ToList(), item.Indexes!.ToList());
            script = SchemaCompareService.TableCreateScript(item.Schema, item.Name, parts);
            definition = SchemaCompareService.TableDefinition(item.Schema, item.Name, parts);
        }
        else
        {
            static string Escape(string name) => name.Replace("]", "]]");
            script = $"CREATE TYPE [{Escape(item.Schema)}].[{Escape(item.Name)}] AS TABLE (\n  {string.Join(",\n  ", columns.Select(column => column.Definition))}\n);";
            definition = $"TABLE TYPE [{Escape(item.Schema)}].[{Escape(item.Name)}]\n  {string.Join("\n  ", columns.Select(column => column.Definition))}";
        }
        return item with { CreateScript = script, Definition = definition, Columns = columns };
    }

    internal static string RewriteColumn(string sql, SchemaPollingOptions options)
    {
        var tokens = SqlTokens(sql);
        // Computed expressions are SQL authored by the user, not type metadata.
        if (tokens.Length < 2 || tokens[1].Value.Equals("AS", StringComparison.OrdinalIgnoreCase)) return sql;
        var edits = new List<(int Start, int Length, string Text)>();
        for (var index = 2; index < tokens.Length; index++)
        {
            var token = tokens[index];
            if (token.Value.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)) break;
            if (token.Value.Equals("COLLATE", StringComparison.OrdinalIgnoreCase) && index + 1 < tokens.Length)
            {
                var name = tokens[++index];
                var start = token.Index;
                while (start > 0 && sql[start - 1] == ' ') start--;
                var replacement = options.Comparison!.IgnoreColumnCollation ? "" : " COLLATE " + Quote(name.Value);
                edits.Add((start, name.Index + name.Length - start, replacement));
            }
            else if (options.IgnoreDefaultConstraintNames && token.Value.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase)
                && index + 2 < tokens.Length && tokens[index + 2].Value.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase))
            {
                edits.Add((token.Index, tokens[index + 2].Index - token.Index, ""));
                break;
            }
        }
        foreach (var edit in edits.OrderByDescending(edit => edit.Start)) sql = sql.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);
        return sql;
    }

    private static string Quote(string name) => name.StartsWith('[') ? name : "[" + name.Replace("]", "]]") + "]";

    internal static bool RequiresCollationRewrite(string current, string previous, string key)
    {
        static int Count(string sql) => SqlTokens(sql).Count(token => token.Value.Equals("COLLATE", StringComparison.OrdinalIgnoreCase));
        return key.Split('|')[0] is "Table" or "TableType" && Count(previous) > Count(current);
    }

    internal static bool Equivalent(string current, string previous, SchemaCompareOptions options)
    {
        // The comparison normalizer has metadata regex rules. Independently
        // protect literal contents so ignored clauses can never hide data edits.
        static IEnumerable<string> Literals(string sql) => SqlTokens(sql).Where(token => token.Value.StartsWith('\'')).Select(token => token.Value);
        return Literals(current).SequenceEqual(Literals(previous), StringComparer.Ordinal)
            && SchemaCompareService.Normalize(current, options) == SchemaCompareService.Normalize(previous, options);
    }
}
