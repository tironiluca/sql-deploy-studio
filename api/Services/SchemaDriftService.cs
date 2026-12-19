using System.Text.Json;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record SchemaDriftRequest(Guid SnapshotId, Guid[]? TargetIds, string[]? Tags, string[]? ObjectTypes, SchemaCompareOptions? Options);
public sealed record SchemaDriftObjectView(string Key, string Type, string Status);
// Missing = in the baseline but absent from the connection; Extra = on the
// connection but not in the baseline; Different = on both with different definitions.
public sealed record SchemaDriftTargetView(Guid TargetId, string TargetName, string[] Tags, string? Error,
    int Identical, int Different, int Missing, int Extra, bool InSync, SchemaDriftObjectView[] Objects, bool ObjectsTruncated);
public sealed record SchemaDriftView(Guid SnapshotId, string SnapshotLabel, string[] ObjectTypes, int BaselineObjectCount, SchemaDriftTargetView[] Targets, DateTime GeneratedAt);

// Compares one stored snapshot (the "golden" baseline) with the live schema of
// many connections, so the ones that have wandered from the standard stand out.
public sealed class SchemaDriftService
{
    private const int MaxObjectsPerTarget = 500;
    private readonly CryptoService _crypto;
    private readonly int _maxConcurrency;

    public SchemaDriftService(CryptoService crypto, IConfiguration configuration)
    {
        _crypto = crypto;
        _maxConcurrency = Math.Clamp(configuration.GetValue<int?>("Deployment:MaxConcurrentTargets") ?? 10, 1, 64);
    }

    public static string Label(SchemaSnapshot snapshot)
        => string.IsNullOrWhiteSpace(snapshot.Description) ? $"{snapshot.SourceTargetName} · {snapshot.Environment}" : $"{snapshot.SourceTargetName} · {snapshot.Environment} ({snapshot.Description})";

    public async Task<SchemaDriftView> BuildAsync(SchemaSnapshot snapshot, IReadOnlyList<Target> targets, IEnumerable<string>? requestedTypes,
        SchemaCompareOptions? options, SchemaCompareService.ConstraintNameOverrides? overrides, CancellationToken ct = default)
    {
        // The baseline defines what "complete" means: capturing a connection with
        // more object types than the snapshot holds would report them all as extra.
        var snapshotTypes = snapshot.ObjectTypes.Length > 0 ? snapshot.ObjectTypes : SchemaCompareService.SupportedObjectTypes.ToArray();
        var types = requestedTypes?.Where(t => snapshotTypes.Contains(t, StringComparer.OrdinalIgnoreCase)).ToArray() is { Length: > 0 } subset ? subset : snapshotTypes;
        var typeSet = types.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var comparer = snapshot.Engine == DatabaseEngines.SqlServer ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var baseline = (JsonSerializer.Deserialize<List<SchemaSnapshotObject>>(snapshot.Content) ?? [])
            .Where(o => typeSet.Contains(o.Type) && !MigrationVerifyService.IsHistoryTable(o.Key))
            .ToDictionary(o => o.Key, comparer);

        using var gate = new SemaphoreSlim(_maxConcurrency);
        var results = await Task.WhenAll(targets.Select(async target =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (target.Engine != snapshot.Engine) return new SchemaDriftTargetView(target.Id, target.Name, target.Tags, NativeSchema.DifferentEngines, 0, 0, 0, 0, false, [], false);
                return await CompareTargetAsync(target, baseline, types, options, overrides, ct);
            }
            finally { gate.Release(); }
        }));
        return new SchemaDriftView(snapshot.Id, Label(snapshot), types, baseline.Count,
            results.OrderBy(r => r.InSync).ThenBy(r => r.TargetName, StringComparer.OrdinalIgnoreCase).ToArray(), DateTime.UtcNow);
    }

    private async Task<SchemaDriftTargetView> CompareTargetAsync(Target target, IReadOnlyDictionary<string, SchemaSnapshotObject> baseline, string[] types,
        SchemaCompareOptions? options, SchemaCompareService.ConstraintNameOverrides? overrides, CancellationToken ct)
    {
        try
        {
            var live = (await NativeSchema.CaptureAsync(target.Engine, _crypto.Decrypt(target.EncryptedConnectionString), types, ct))
                .Where(kv => !MigrationVerifyService.IsHistoryTable(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, target.Engine == DatabaseEngines.SqlServer ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            return Summarize(target, SchemaCompareService.Compare(baseline, live, options, overrides));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SchemaDriftTargetView(target.Id, target.Name, target.Tags, ex.Message, 0, 0, 0, 0, false, [], false);
        }
    }

    // The baseline is the "source" side of the compare, so SourceOnly means the
    // connection lacks something the baseline has.
    internal static SchemaDriftTargetView Summarize(Target target, IReadOnlyList<SchemaObjectView> comparison)
    {
        var drifted = comparison.Where(o => o.Status != "Identical")
            .OrderBy(o => o.Status == "Different" ? 0 : o.Status == "SourceOnly" ? 1 : 2).ThenBy(o => o.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        var missing = drifted.Count(o => o.Status == "SourceOnly");
        var extra = drifted.Count(o => o.Status == "DestinationOnly");
        var different = drifted.Count(o => o.Status == "Different");
        return new SchemaDriftTargetView(target.Id, target.Name, target.Tags, null, comparison.Count - drifted.Length, different, missing, extra, drifted.Length == 0,
            drifted.Take(MaxObjectsPerTarget).Select(o => new SchemaDriftObjectView(o.Key, o.Type, o.Status == "SourceOnly" ? "Missing" : o.Status == "DestinationOnly" ? "Extra" : "Different")).ToArray(),
            drifted.Length > MaxObjectsPerTarget);
    }
}
