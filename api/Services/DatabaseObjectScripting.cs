using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Generates editor text only. Execution stays on the existing query script path.
internal static class DatabaseObjectScripting
{
    internal static bool IsAction(string action) => action is "create" or "alter" or "createOrAlter" or "drop";

    internal static string Build(DatabaseObjectDetailView item, string action)
    {
        if (!IsAction(action)) throw new ArgumentException("Unknown script action.");
        var keyword = item.Type switch {
            "procedure" => "PROCEDURE", "scalarFunction" or "tableFunction" => "FUNCTION", "view" => "VIEW",
            _ => throw new InvalidOperationException("Scripting is available for stored procedures, functions, and views.")
        };
        var name = $"[{item.Schema.Replace("]", "]]")}].[{item.Name.Replace("]", "]]")}]";
        if (action == "drop") return $"DROP {keyword} {name};\nGO\n";
        if (item.DefinitionTruncated) throw new InvalidOperationException("The object definition exceeds the explorer size limit and cannot be scripted completely.");
        if (string.IsNullOrWhiteSpace(item.Definition)) throw new InvalidOperationException("The object definition is unavailable. Check VIEW DEFINITION permission and whether the object is encrypted or uses CLR.");

        var definition = item.Definition;
        var parsed = new TSql160Parser(item.UsesQuotedIdentifier).Parse(new StringReader(definition), out var errors);
        if (errors.Count != 0 || parsed is not TSqlScript { Batches.Count: 1 } script || script.Batches[0].Statements.Count != 1)
            throw new InvalidOperationException("The stored definition could not be parsed for scripting.");
        var statement = script.Batches[0].Statements[0];
        var objectName = statement switch {
            ProcedureStatementBody procedure when item.Type == "procedure" => procedure.ProcedureReference.Name,
            FunctionStatementBody function when item.Type is "scalarFunction" or "tableFunction" => function.Name,
            ViewStatementBody view when item.Type == "view" => view.SchemaObjectName,
            _ => throw new InvalidOperationException("The stored definition does not match the selected object type.")
        };
        var command = action switch { "create" => "CREATE", "alter" => "ALTER", _ => "CREATE OR ALTER" };
        // Replace tokens by offset, preserving comments, formatting and the body.
        // Rename the declaration too: sp_rename leaves the old module text behind.
        var first = script.ScriptTokenStream[statement.FirstTokenIndex];
        var edits = new List<(int Offset, int Length, string Text)> {
            (first.Offset, first.Text.Length, command),
            (objectName.StartOffset, objectName.FragmentLength, name)
        };
        // A stored CREATE OR ALTER keeps its OR and ALTER tokens; drop them with the whitespace after each.
        var tokens = script.ScriptTokenStream;
        for (var index = statement.FirstTokenIndex + 1; tokens[index].Offset < objectName.StartOffset; index++)
        {
            if (tokens[index].TokenType is not (TSqlTokenType.Or or TSqlTokenType.Alter)) continue;
            var length = tokens[index].Text.Length;
            for (var next = index + 1; tokens[next].TokenType == TSqlTokenType.WhiteSpace; next++) length += tokens[next].Text.Length;
            edits.Add((tokens[index].Offset, length, ""));
        }
        foreach (var edit in edits.OrderByDescending(edit => edit.Offset))
            definition = definition.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text);
        return $"SET ANSI_NULLS {(item.UsesAnsiNulls ? "ON" : "OFF")};\nGO\nSET QUOTED_IDENTIFIER {(item.UsesQuotedIdentifier ? "ON" : "OFF")};\nGO\n{definition.TrimEnd()}\nGO\n";
    }
}
