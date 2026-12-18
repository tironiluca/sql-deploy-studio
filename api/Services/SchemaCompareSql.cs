using System.Text;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Keep these rules in sync with web/src/sql/schemaCompare.ts. Apply metadata
// rules to SQL tokens before formatting rules, never to literals or identifiers.
internal static class SchemaCompareSql
{
    private static readonly Regex Tokens = new(@"\G(?:--[^\r\n]*|N?'(?:[^']|'')*'|\[(?:[^\]]|\]\])*\]|""(?:[^""]|"""")*""|\s+|[\p{L}\p{N}_@#$]+|.)", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex OrdinaryIdentifier = new(@"^[\p{L}_@#][\p{L}\p{N}_@#$]*$");
    private sealed class Token(string text)
    {
        public string Text { get; } = text;
        public string Value { get; set; } = text;
        public bool Ignored { get; set; }
        public bool Space => char.IsWhiteSpace(Text[0]);
        public bool Comment => Text.StartsWith("--") || Text.StartsWith("/*");
        public bool Literal => Text.StartsWith('\'') || Text.StartsWith("N'", StringComparison.OrdinalIgnoreCase);
        public bool Identifier => Text.StartsWith('[') || Text.StartsWith('"');
    }

    private static string IdentifierName(string text) => text.StartsWith('[') ? text[1..^1].Replace("]]", "]")
        : text.StartsWith('"') ? text[1..^1].Replace("\"\"", "\"") : text;

    private static IEnumerable<Token> Tokenize(string sql)
    {
        for (var index = 0; index < sql.Length;)
        {
            var start = index;
            if (sql.AsSpan(index).StartsWith("/*"))
            {
                var depth = 1; index += 2;
                while (index < sql.Length && depth > 0)
                {
                    if (sql.AsSpan(index).StartsWith("/*")) { depth++; index += 2; }
                    else if (sql.AsSpan(index).StartsWith("*/")) { depth--; index += 2; }
                    else index++;
                }
            }
            else index += Tokens.Match(sql, index).Length;
            yield return new Token(sql[start..index]);
        }
    }

    private static readonly Regex Word = new(@"^[\p{L}\p{N}_@#$]+$");

    // Index of the first character that is neither whitespace nor a comment.
    // sys.sql_modules keeps the text as it was submitted, so a definition often
    // opens with a header comment before CREATE.
    internal static int SkipLeadingTrivia(string sql)
    {
        var index = 0;
        foreach (var token in Tokenize(sql))
        {
            if (!token.Space && !token.Comment) break;
            index += token.Text.Length;
        }
        return index;
    }

    // Whether `word` appears as a keyword in code - not in a comment, a string
    // literal or a quoted name. Used for WITH SCHEMABINDING in a module's text.
    internal static bool HasKeyword(string sql, string word) =>
        Tokenize(sql).Any(token => !token.Comment && !token.Literal && !token.Identifier && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase));

    internal static IEnumerable<string> DelimitedIdentifiers(string sql) =>
        Tokenize(sql).Where(token => token.Identifier).Select(token => IdentifierName(token.Text));

    // Dotted names - [dbo].[Orders], dbo.Orders or Orders - found in code, never
    // in comments or string literals. Each name is returned as its unquoted parts.
    internal static IReadOnlyList<string[]> NameChains(string sql)
    {
        var chains = new List<string[]>(); var chain = new List<string>(); var afterDot = false;
        void Flush() { if (chain.Count > 0) chains.Add(chain.ToArray()); chain.Clear(); afterDot = false; }
        foreach (var token in Tokenize(sql))
        {
            if (token.Comment) continue;
            if (token.Text == ".") { if (chain.Count > 0) afterDot = true; continue; }
            if (token.Space || token.Literal || !(token.Identifier || Word.IsMatch(token.Text))) { Flush(); continue; }
            if (chain.Count > 0 && !afterDot) Flush();
            chain.Add(IdentifierName(token.Text)); afterDot = false;
        }
        Flush();
        return chains;
    }

    private static readonly HashSet<string> SystemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "bigint", "binary", "bit", "char", "date", "datetime", "datetime2", "datetimeoffset", "decimal", "float", "geography", "geometry", "hierarchyid", "image", "int",
        "money", "nchar", "ntext", "numeric", "nvarchar", "real", "smalldatetime", "smallint", "smallmoney", "sql_variant", "sysname", "text", "time", "timestamp",
        "tinyint", "uniqueidentifier", "varbinary", "varchar", "xml"
    };

    // Whether the column is declared with an alias type (CREATE TYPE ... FROM) rather than a system type.
    // The catalog still reports the base type's collation for such a column, but SQL Server refuses a
    // COLLATE clause on an alias type, so a script has to leave it out.
    internal static bool UsesAliasType(string definition)
    {
        var significant = Tokenize(definition).Where(token => !token.Space && !token.Comment).Take(2).ToArray();
        if (significant.Length < 2 || significant[1].Literal) return false;
        if (!significant[1].Identifier && significant[1].Text.Equals("AS", StringComparison.OrdinalIgnoreCase)) return false;
        return !SystemTypes.Contains(IdentifierName(significant[1].Text));
    }

    // The column definition without its leading [name]: its type, nullability, identity, default and so on.
    internal static string AfterColumnName(string definition)
    {
        var first = Tokenize(definition).FirstOrDefault(token => !token.Space && !token.Comment);
        if (first is null) return definition;
        var start = definition.IndexOf(first.Text, StringComparison.Ordinal);
        return definition[(start + first.Text.Length)..].Trim();
    }

    internal sealed record ColumnDefault(string? Name, string Expression);

    // Catalog column definitions place the DEFAULT clause last.
    internal static (string Definition, ColumnDefault? Default) SplitColumnDefault(SchemaSnapshotColumn column)
    {
        var definition = column.Definition;
        var tokens = Tokenize(definition).ToArray();
        var significant = Enumerable.Range(0, tokens.Length).Where(index => !tokens[index].Space && !tokens[index].Comment).ToArray();
        bool Is(int position, string keyword) => tokens[significant[position]].Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);
        if (significant.Length < 4 || Is(1, "AS")) return (definition, null);

        for (var position = 2; position < significant.Length - 1; position++)
        {
            if (!Is(position, "DEFAULT")) continue;
            var named = position >= 4 && Is(position - 2, "CONSTRAINT");
            var start = significant[named ? position - 2 : position];
            var name = named ? IdentifierName(tokens[significant[position - 1]].Text) : column.DefaultConstraintName;
            var expression = string.Concat(tokens.Skip(significant[position] + 1).Select(token => token.Text)).Trim();
            var declaration = string.Concat(tokens.Take(start).Select(token => token.Text)).TrimEnd();
            return (declaration, new ColumnDefault(name, expression));
        }
        return (definition, null);
    }

    // [name] where it names a column, in a constraint, index or computed column: only a bracketed
    // identifier counts, never a literal, a comment or the part of a name after a dot.
    internal static string RenameBracketedIdentifier(string sql, string from, string to)
    {
        var output = new StringBuilder(); string? previous = null; var changed = false;
        foreach (var token in Tokenize(sql))
        {
            var text = token.Text;
            if (!token.Space && !token.Comment)
            {
                if (token.Text.StartsWith('[') && previous != "." && IdentifierName(token.Text).Equals(from, StringComparison.OrdinalIgnoreCase))
                {
                    text = "[" + to.Replace("]", "]]", StringComparison.Ordinal) + "]"; changed = true;
                }
                previous = token.Text;
            }
            output.Append(text);
        }
        return changed ? output.ToString() : sql;
    }

    // Drops the "CONSTRAINT [name]" in front of a column's DEFAULT so SQL Server picks the name.
    internal static string RemoveColumnDefaultConstraintName(string definition)
    {
        var tokens = Tokenize(definition).ToArray();
        var significant = Enumerable.Range(0, tokens.Length).Where(index => !tokens[index].Space && !tokens[index].Comment).ToArray();
        bool Keyword(int position, string word) => position < significant.Length && !tokens[significant[position]].Identifier && !tokens[significant[position]].Literal
            && tokens[significant[position]].Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        if (significant.Length < 5 || Keyword(1, "AS")) return definition;
        for (var position = 2; position + 2 < significant.Length; position++)
        {
            if (Keyword(position, "DEFAULT")) break;
            if (!Keyword(position, "CONSTRAINT") || !Keyword(position + 2, "DEFAULT")) continue;
            var start = significant[position]; var end = significant[position + 1];
            while (end + 1 < tokens.Length && tokens[end + 1].Space) end++;
            return string.Concat(tokens.Take(start).Concat(tokens.Skip(end + 1)).Select(token => token.Text));
        }
        return definition;
    }

    // Removes the COLLATE clause a column definition carries so the destination
    // keeps its own default. Computed columns and DEFAULT expressions are SQL
    // somebody wrote, so a COLLATE inside them stays.
    internal static string RemoveColumnCollation(string definition)
    {
        var tokens = Tokenize(definition).ToArray();
        var significant = Enumerable.Range(0, tokens.Length).Where(index => !tokens[index].Space && !tokens[index].Comment).ToArray();
        bool Keyword(int position, string word) => !tokens[significant[position]].Identifier && !tokens[significant[position]].Literal
            && tokens[significant[position]].Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        if (significant.Length < 4 || Keyword(1, "AS")) return definition;
        for (var position = 2; position + 1 < significant.Length; position++)
        {
            if (Keyword(position, "DEFAULT") || Keyword(position, "CONSTRAINT")) break;
            if (!Keyword(position, "COLLATE")) continue;
            var name = tokens[significant[position + 1]];
            if (!name.Identifier && !OrdinaryIdentifier.IsMatch(name.Text)) break;
            var start = significant[position];
            while (start > 0 && tokens[start - 1].Space) start--;
            return string.Concat(tokens.Take(start).Concat(tokens.Skip(significant[position + 1] + 1)).Select(token => token.Text));
        }
        return definition;
    }

    // Change only the inline DEFAULT constraint name, preserving identifiers,
    // literals and expressions elsewhere in the column definition.
    internal static string RenameColumnDefaultConstraint(string definition, string newName)
    {
        var tokens = Tokenize(definition).ToArray();
        var significant = tokens.Where(token => !token.Space && !token.Comment).ToArray();
        bool Keyword(int position, string word) => !significant[position].Identifier && !significant[position].Literal
            && significant[position].Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        if (significant.Length < 4 || Keyword(1, "AS")) return definition;
        for (var position = 2; position + 2 < significant.Length; position++)
        {
            if (Keyword(position, "DEFAULT")) break;
            if (!Keyword(position, "CONSTRAINT") || !Keyword(position + 2, "DEFAULT")) continue;
            significant[position + 1].Value = $"[{newName.Replace("]", "]]", StringComparison.Ordinal)}]";
            return string.Concat(tokens.Select(token => token.Value));
        }
        return definition;
    }

    internal static bool IsComputedColumn(string definition)
    {
        var tokens = Tokenize(definition).Where(token => !token.Space && !token.Comment).Take(2).ToArray();
        return tokens.Length == 2 && !tokens[1].Identifier && tokens[1].Text.Equals("AS", StringComparison.OrdinalIgnoreCase);
    }

    // Deliberately limited to a single column's string equality OR-list or IN-list.
    // Functions, mixed columns, AND, NOT, COLLATE and arbitrary predicates stay exact.
    private static void NormalizeCheckValueLists(Token[] tokens, SchemaCompareOptions options)
    {
        var significant = tokens.Where(token => !token.Space && !token.Comment).ToArray();
        bool Is(int index, string value) => index < significant.Length && !significant[index].Identifier && !significant[index].Literal
            && significant[index].Text.Equals(value, StringComparison.OrdinalIgnoreCase);
        int Close(int first, int end)
        {
            var depth = 0;
            for (var index = first; index < end; index++)
            {
                if (Is(index, "(")) depth++;
                if (Is(index, ")") && --depth == 0) return index;
            }
            return -1;
        }
        for (var index = 0; index < significant.Length; index++)
        {
            if (!Is(index, "CHECK")) continue;
            var first = index + 1;
            if (Is(first, "NOT") && Is(first + 1, "TRUSTED")) first += 2;
            if (Is(first, "DISABLED")) first++;
            if (Is(first, "NOT") && Is(first + 1, "FOR") && Is(first + 2, "REPLICATION")) first += 3;
            if (!Is(first, "(")) continue;
            var last = Close(first, significant.Length);
            if (last < 0) continue;
            var startToken = Array.IndexOf(tokens, significant[first]); var endToken = Array.IndexOf(tokens, significant[last]);
            if (!options.IgnoreComments && tokens[startToken..(endToken + 1)].Any(token => token.Comment)) continue;
            string? column = null; var values = new List<string>();
            bool Column(int position)
            {
                var token = significant[position];
                if (token.Literal || token.Ignored || !(token.Identifier || OrdinaryIdentifier.IsMatch(token.Text))) return false;
                if (column is not null && column != token.Value) return false;
                column = token.Value; return true;
            }
            bool Parse(int begin, int end)
            {
                while (Is(begin, "(") && Close(begin, end) == end - 1) { begin++; end--; }
                var part = begin;
                for (var position = begin; position < end; position++)
                {
                    if (Is(position, "(")) { position = Close(position, end); if (position < 0) return false; }
                    else if (Is(position, "OR")) { if (!Parse(part, position)) return false; part = position + 1; }
                }
                if (part != begin) return Parse(part, end);
                if (end - begin == 3 && Column(begin) && Is(begin + 1, "=") && significant[begin + 2].Literal)
                { values.Add(significant[begin + 2].Value); return true; }
                if (end - begin < 5 || !Column(begin) || !Is(begin + 1, "IN") || !Is(begin + 2, "(") || Close(begin + 2, end) != end - 1) return false;
                for (var position = begin + 3; position < end - 1; position += 2)
                {
                    if (!significant[position].Literal || (position + 1 < end - 1 && !Is(position + 1, ","))) return false;
                    values.Add(significant[position].Value);
                }
                return (end - begin) % 2 == 1;
            }
            if (!Parse(first, last + 1) || values.Count < 2 || column?.IndexOfAny(['\r', '\n']) >= 0
                || values.Any(value => value.IndexOfAny(['\r', '\n']) >= 0)
                || values.Select(value => value.StartsWith("N'", StringComparison.OrdinalIgnoreCase)).Distinct().Count() != 1) continue;
            for (var position = startToken; position <= endToken; position++) tokens[position].Ignored = true;
            significant[first].Ignored = false;
            significant[first].Value = $"({column} IN ({string.Join(",", values.Order(StringComparer.Ordinal))}))";
        }
    }

    internal static string Normalize(string sql, SchemaCompareOptions options)
    {
        var tokens = Tokenize(sql).ToArray();
        var significant = Enumerable.Range(0, tokens.Length).Where(index => !tokens[index].Space && !tokens[index].Comment).ToArray();
        bool Is(int position, string word) => position >= 0 && position < significant.Length
            && !tokens[significant[position]].Identifier && !tokens[significant[position]].Literal
            && tokens[significant[position]].Text.Equals(word, StringComparison.OrdinalIgnoreCase);
        void Ignore(int first, int last, bool leadingSpace = false, bool trailingSpace = false)
        {
            var start = significant[first]; var end = significant[last];
            if (leadingSpace) while (start > 0 && tokens[start - 1].Space) start--;
            if (trailingSpace) while (end + 1 < tokens.Length && tokens[end + 1].Space) end++;
            for (var index = start; index <= end; index++)
                if (!tokens[index].Comment || options.IgnoreComments) tokens[index].Ignored = true;
        }
        void IgnoreIdentityValue(int first, int last, string replacement)
        {
            if (first > last) return;
            var value = string.Concat(significant[first..(last + 1)].Select(index => tokens[index].Text));
            if (!Regex.IsMatch(value, @"^[+-]?\d+$")) return;
            Ignore(first, last);
            tokens[significant[first]].Ignored = false;
            tokens[significant[first]].Value = replacement;
        }
        for (var position = 0; position < significant.Length; position++)
        {
            var token = tokens[significant[position]];
            if (options.IgnoreDefaultSchemaQualifiers && !string.IsNullOrWhiteSpace(options.DefaultSchema)
                && !token.Literal && IdentifierName(token.Text).Equals(options.DefaultSchema.Trim(), StringComparison.OrdinalIgnoreCase) && Is(position + 1, "."))
                Ignore(position, position + 1, trailingSpace: true);
            if (options.IgnoreColumnCollation && Is(position, "COLLATE") && position + 1 < significant.Length)
            {
                var name = tokens[significant[position + 1]];
                if (name.Identifier || OrdinaryIdentifier.IsMatch(name.Text)) Ignore(position, position + 1, leadingSpace: true);
            }
            var check = options.IgnoreWithNocheckOnCheckConstraints && Is(position, "CHECK");
            var foreignKey = options.IgnoreWithNocheckOnForeignKeys && Is(position, "FOREIGN") && Is(position + 1, "KEY");
            var marker = position + (foreignKey ? 2 : 1);
            if ((check || foreignKey) && Is(marker, "NOT") && Is(marker + 1, "TRUSTED")) Ignore(marker, marker + 1, leadingSpace: true);
            if ((options.IgnoreIdentitySeed || options.IgnoreIncrement) && Is(position, "IDENTITY") && Is(position + 1, "("))
            {
                var comma = position + 2;
                while (comma < significant.Length && !Is(comma, ",") && !Is(comma, ")")) comma++;
                var close = comma + 1;
                while (close < significant.Length && !Is(close, ")")) close++;
                if (Is(comma, ",") && Is(close, ")"))
                {
                    if (options.IgnoreIdentitySeed) IgnoreIdentityValue(position + 2, comma - 1, "0");
                    if (options.IgnoreIncrement) IgnoreIdentityValue(comma + 1, close - 1, "1");
                }
            }
        }
        if (options.IgnoreComments)
            for (var index = 0; index < tokens.Length; index++)
                if (tokens[index].Comment)
                    for (var space = index - 1; space >= 0 && tokens[space].Space; space--) tokens[space].Ignored = true;
        foreach (var token in tokens)
        {
            var value = token.Value;
            if (token.Identifier && options.IgnoreIdentifierDelimiters)
            {
                value = IdentifierName(value);
                // Preserve unusual identifier contents as one token, including
                // escaped closing brackets and apostrophes in object names.
                if (!OrdinaryIdentifier.IsMatch(value)) value = "[" + value.Replace("]", "]]") + "]";
            }
            if (options.IgnoreCase && token.Literal && value.StartsWith("n'", StringComparison.Ordinal)) value = "N" + value[1..];
            if (options.IgnoreCase && !token.Literal && !token.Comment) value = value.ToUpperInvariant();
            token.Value = value;
        }
        if (options.IgnoreCheckConstraintValueOrder) NormalizeCheckValueLists(tokens, options);
        var output = new StringBuilder(); var pendingSpace = false; Token? previousToken = null;
        foreach (var token in tokens)
        {
            if (token.Ignored) continue;
            if (token.Comment && options.IgnoreComments) { pendingSpace = output.Length > 0; continue; }
            if (token.Space && options.IgnoreWhitespace)
            {
                // A retained -- comment must end before the next SQL token.
                if (previousToken?.Text.StartsWith("--") == true && token.Text.Contains('\n')) { output.Append('\n'); pendingSpace = false; }
                else pendingSpace = output.Length > 0;
                continue;
            }
            var value = token.Value;
            if (options.IgnoreWhitespace && !token.Space) pendingSpace = output.Length > 0;
            if (pendingSpace)
            {
                if (RequiresSeparator(output.Length > 0 ? output[^1] : '\0', value)) output.Append(' ');
                pendingSpace = false;
            }
            output.Append(value); previousToken = token;
        }
        return output.ToString().Trim();
    }

    private static bool RequiresSeparator(char previous, string value)
    {
        static bool Word(char character) => char.IsLetterOrDigit(character) || character is '_' or '@' or '#' or '$';
        var current = value[0];
        return ((Word(previous) || previous is ']' or '"' or ')' or '\'') && (Word(current) || current is '[' or '"' or '\''))
            || (previous == '-' && current == '-') || (previous == '/' && current == '*') || (previous == '*' && current == '/')
            || (value.StartsWith("--") && previous != '\0');
    }
}
