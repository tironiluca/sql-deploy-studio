using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SqlDeploy.Api.Services;

// Kept beside the SQL library so workspace backups and script copies carry the
// grouping information without changing SQL hashes or applied migration IDs.
public sealed record MigrationMetadata(string Topic = "", string ReleaseVersion = "", int Step = 0)
{
    public static MigrationMetadata Empty { get; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Topic is not null && ReleaseVersion is not null
        && Topic.Length <= 100 && ReleaseVersion.Length <= 100 && Step >= 0;
    public MigrationMetadata Normalize() => new(Topic.Trim(), ReleaseVersion.Trim(), Step);
}

internal static class MigrationMetadataStore
{
    private const string FileName = ".sql-deploy-metadata.json";
    public static Dictionary<string, MigrationMetadata> Read(string directory) =>
        File.Exists(Path.Combine(directory, FileName))
            ? JsonSerializer.Deserialize<Dictionary<string, MigrationMetadata>>(File.ReadAllText(Path.Combine(directory, FileName)))
                ?? new(StringComparer.Ordinal)
            : new(StringComparer.Ordinal);

    public static void Write(string directory, Dictionary<string, MigrationMetadata> metadata)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
        if (metadata.Count == 0 && !File.Exists(path)) return;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(metadata)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string Revision(string content, MigrationMetadata metadata) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(content + (metadata == MigrationMetadata.Empty ? "" : "\0" + JsonSerializer.Serialize(metadata)))));
}

public static class MigrationOrder
{
    public static IOrderedEnumerable<Migration> Sort(IEnumerable<Migration> migrations) => migrations
        .OrderBy(m => m.Topic, StringComparer.Ordinal)
        .ThenBy(m => m.ReleaseVersion, StringComparer.Ordinal)
        .ThenBy(m => m.Step)
        .ThenBy(m => m.Version, StringComparer.Ordinal)
        .ThenBy(m => m.FileName, StringComparer.Ordinal);
}
