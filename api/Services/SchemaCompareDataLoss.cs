using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// BlockOnPossibleDataLoss, as Visual Studio's schema compare has it: the update
// script refuses to run when a table or stored column drop could lose data. The checks sit in a batch
// of their own at the very top, so a blocked run has changed nothing yet. The
// application's runner stops at the first batch that fails; in a tool that keeps
// going after an error, run the script with "stop on error" turned on.
public sealed partial class SchemaCompareService
{
    private static string DataLossGuard(IEnumerable<SchemaSnapshotObject> droppedTables)
    {
        var tables = droppedTables.Where(table => table.Type == "Table").ToArray();
        if (tables.Length == 0) return string.Empty;
        var guard = new System.Text.StringBuilder("\n-- Block on possible data loss is on: this script stops before changes if a table affected by a table or stored column drop holds rows.\n");
        foreach (var table in tables)
        {
            var name = Qualified(table);
            guard.AppendLine($"IF OBJECT_ID({SqlLiteral(name)}, N'U') IS NOT NULL AND EXISTS (SELECT TOP (1) 1 FROM {name})");
            guard.AppendLine($"    THROW 50000, {SqlLiteral($"Rows were detected in {name}. The schema update is terminating because data loss might occur.")}, 1;");
        }
        guard.Append("GO");
        return guard.ToString();
    }
}
