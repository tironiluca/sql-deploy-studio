using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SqlDeploy.Api.Services
{
  public record Migration(string Version, string UpSql, string DownSql, byte[] Sha256, string FileName, MigrationTransactionMode TransactionMode = MigrationTransactionMode.Atomic,
    string Topic = "", string ReleaseVersion = "", int Step = 0);

  public class MigrationParser
  {
    // Shared with migration-file mutations: an enumerated file must remain
    // present until its SQL has been read into the deployment's snapshot.
    internal static readonly object FileAccessLock = new();
    // Use verbatim strings so backslashes aren’t treated as escapes
    private static readonly Regex UpRe = new Regex(
      @"--\s*\+migrate\s+Up(.*?)--\s*\+migrate\s+Down",
      RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly Regex DownRe = new Regex(
      @"--\s*\+migrate\s+Down(.*)$",
      RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    internal static readonly Regex TransactionDeclarationRe = new Regex(
      @"^[^\S\r\n]*--[^\S\r\n]*\+migrate[^\S\r\n]+Transaction\b([^\r\n]*)\r?$",
      RegexOptions.Multiline | RegexOptions.IgnoreCase
    );

    private static readonly char[] PathSeparators = ['/', '\\'];

    // Where the Up and Down scripts sit in a file's text. A file with neither
    // marker is all Up; one with only a Down marker has an empty Up range.
    internal static (Range Up, Range? Down) Sections(string text)
    {
      var upMatch = UpRe.Match(text);
      var downMatch = DownRe.Match(text);
      var up = upMatch.Success ? upMatch.Groups[1] : null;
      var down = downMatch.Success ? downMatch.Groups[1] : null;
      return (
        up is not null ? new Range(up.Index, up.Index + up.Length) : down is null ? new Range(0, text.Length) : new Range(0, 0),
        down is not null ? new Range(down.Index, down.Index + down.Length) : null);
    }

    // A migration's version is the file-name text before the first underscore.
    // Both separators are honoured on every OS: Path.GetFileName on Linux
    // would leave a Windows-style path (C:\site\Migrations\0002_x.sql) intact.
    public static string VersionOf(string fileName) => fileName[(fileName.LastIndexOfAny(PathSeparators) + 1)..].Split('_')[0];

    public IReadOnlyList<Migration> Load(string path)
    {
      lock (FileAccessLock)
      {
        var list = new List<Migration>();
        Directory.CreateDirectory(path);
        var metadata = MigrationMetadataStore.Read(path);

        foreach (var file in Directory.EnumerateFiles(path, "*.sql").OrderBy(p => p))
        {
          var version = VersionOf(file);
          var text = File.ReadAllText(file);
          var declarations = TransactionDeclarationRe.Matches(text);
          var transactionMode = MigrationTransactionMode.Atomic;
          var declaredMode = declarations.Count == 1 ? declarations[0].Groups[1].Value.Trim() : "Atomic";
          if (declarations.Count > 1 || !declaredMode.Equals("Atomic",StringComparison.OrdinalIgnoreCase) && !declaredMode.Equals("External",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Migration {version} must declare at most one Transaction Atomic or Transaction External mode.");
          if (declaredMode.Equals("External",StringComparison.OrdinalIgnoreCase)) transactionMode = MigrationTransactionMode.External;

          // A plain .sql upload is a one-way migration: execute the whole file
          // as its Up script. A file with only a Down marker remains invalid so
          // we never accidentally run its rollback block as an Up migration.
          var (upRange, downRange) = Sections(text);
          var up = text[upRange].Trim();
          var down = downRange is { } d ? text[d].Trim() : string.Empty;

          using var sha = SHA256.Create();
          var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(transactionMode == MigrationTransactionMode.Atomic ? up : "external\0" + up));

          var group = metadata.GetValueOrDefault(Path.GetFileName(file)) ?? MigrationMetadata.Empty;
          list.Add(new Migration(version, up, down, hash, Path.GetFileName(file), transactionMode, group.Topic, group.ReleaseVersion, group.Step));
        }

        return MigrationOrder.Sort(list).ToArray();
      }
    }
  }
}
