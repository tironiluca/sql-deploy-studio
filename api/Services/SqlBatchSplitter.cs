using System.Text;
using System.Text.RegularExpressions;
namespace SqlDeploy.Api.Services {
  public record SqlScriptBatch(string Text, int StartLine, int EndLine);
  // GO is a sqlcmd/SSMS directive, not T-SQL - SQL Server rejects it as a syntax
  // error - so a script that uses it has to be cut into batches client-side and
  // each batch sent on its own, exactly as those tools do.
  public static class SqlBatchSplitter {
    // A separator is a line holding only GO, optionally followed by a repeat
    // count and/or a trailing -- comment. GOTO, GO; etc. don't match.
    private static readonly Regex GoLine = new(
      @"^\s*GO(?:\s+(?<count>\d+))?\s*(?:--.*)?$",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<string> Split(string script) => SplitWithLines(script).Select(batch => batch.Text).ToArray();

    public static IReadOnlyList<SqlScriptBatch> SplitWithLines(string script) {
      var batches = new List<SqlScriptBatch>();
      var current = new StringBuilder();
      var startLine = 1;
      var endLine = 0;
      var blockCommentDepth = 0; // T-SQL block comments nest
      var closer = '\0';         // closing char while inside '...', "..." or [...]

      var lines = script.Split('\n');
      for (var l = 0; l < lines.Length; l++) {
        var line = lines[l];
        if (l == lines.Length - 1 && line.Length == 0) break; // nothing after the final newline

        // A GO inside a block comment or a multi-line string literal is just text.
        var atTopLevel = blockCommentDepth == 0 && closer == '\0';
        if (atTopLevel && GoLine.Match(line) is { Success: true } go) {
          var count = go.Groups["count"].Success && int.TryParse(go.Groups["count"].Value, out var n) ? Math.Max(n, 1) : 1;
          Flush(batches, current, count, startLine, endLine);
          startLine = l + 2;
          continue;
        }

        current.Append(line).Append('\n');
        endLine = l + 1;
        for (var i = 0; i < line.Length; i++) {
          var c = line[i];
          var next = i + 1 < line.Length ? line[i + 1] : '\0';
          if (blockCommentDepth > 0) {
            if (c == '*' && next == '/') { blockCommentDepth--; i++; }
            else if (c == '/' && next == '*') { blockCommentDepth++; i++; }
          } else if (closer != '\0') {
            // A doubled closer ('' or ]]) is an escape: it closes and instantly reopens.
            if (c == closer) closer = '\0';
          } else if (c == '-' && next == '-') {
            break;
          } else if (c == '/' && next == '*') {
            blockCommentDepth++; i++;
          } else if (c == '\'' || c == '"') {
            closer = c;
          } else if (c == '[') {
            closer = ']';
          }
        }
      }
      Flush(batches, current, 1, startLine, endLine);
      return batches;
    }

    private static void Flush(List<SqlScriptBatch> batches, StringBuilder current, int count, int startLine, int endLine) {
      var text = current.ToString();
      current.Clear();
      if (string.IsNullOrWhiteSpace(text)) return;
      for (var i = 0; i < count; i++) batches.Add(new(text, startLine, endLine));
    }
  }
}
