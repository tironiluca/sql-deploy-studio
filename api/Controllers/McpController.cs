using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

/// <summary>
/// Stateless MCP-over-HTTP endpoint for database exploration and operations diagnostics.
/// </summary>
[ApiController]
[Route("mcp")]
public sealed class McpController : ControllerBase
{
    private const string ProtocolVersion = "2025-03-26";
    private const string PollingTool = "operations.schema_polling";
    private const string CheckoutTool = "operations.checkout_storage";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly DatabaseExplorerService _explorer;
    private readonly SqlExecutor _sql;
    private readonly IAuthorizationService _authorization;
    private readonly WorkspaceAccess _workspace;
    private readonly IConfiguration _configuration;

    public McpController(AppDbContext db, CryptoService crypto, DatabaseExplorerService explorer, SqlExecutor sql,
        IAuthorizationService authorization, WorkspaceAccess workspace, IConfiguration configuration)
        => (_db, _crypto, _explorer, _sql, _authorization, _workspace, _configuration) = (db, crypto, explorer, sql, authorization, workspace, configuration);

    [HttpPost]
    public async Task<IActionResult> Post([FromBody] McpJsonRpcRequest request)
    {
        Response.Headers["MCP-Protocol-Version"] = ProtocolVersion;
        if (request.Method == "notifications/initialized") return Accepted();

        object? result = request.Method switch
        {
            "initialize" => new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { tools = new { listChanged = false } },
                serverInfo = new { name = "sql-deploy-explorer", version = "1.0" },
                instructions = "Use the database.* tools against registered targets and the operations.* tools for authorized diagnostics. All tools are read-only."
            },
            "ping" => new { },
            "tools/list" => new { tools = await ListToolsAsync() },
            "tools/call" => await CallToolAsync(request.Params),
            _ => null
        };

        return result is null
            ? JsonRpcError(request.Id, -32601, $"Method '{request.Method}' was not found.")
            : new JsonResult(new { jsonrpc = "2.0", id = ResponseId(request.Id), result });
    }

    private async Task<object> CallToolAsync(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object) return ToolError("tools/call requires an object parameter.");
        var name = GetString(parameters, "name");
        var arguments = parameters.TryGetProperty("arguments", out var value) ? value : default;
        if (string.IsNullOrWhiteSpace(name)) return ToolError("tools/call requires a tool name.");
        if (name is PollingTool or CheckoutTool) return await CallDiagnosticsAsync(name, arguments);

        try
        {
            if (name == "database.list_targets")
            {
                var targets = await _db.Targets.OrderBy(target => target.Name).ToListAsync();
                return ToolResult(targets.Select(target => new TargetView(target.Id, target.Name, target.Tags, "********", Engine:target.Engine)).ToArray());
            }

            var targetIdText = GetString(arguments, "targetId");
            if (!Guid.TryParse(targetIdText, out var targetId)) return ToolError("targetId must be a registered target GUID.");
            var target = await _db.Targets.FindAsync(targetId);
            if (target is null) return ToolError("Target was not found.");
            var connection = await _db.EngineConnectionAsync(target, _crypto);
            try
            {

            object? payload = name switch
            {
                "database.list_catalog" => target.Engine == DatabaseEngines.SqlServer ? await _explorer.GetCatalogAsync(connection) : await NativeCatalog.CatalogAsync(target.Engine, connection, HttpContext.RequestAborted),
                "database.list_relationships" => target.Engine == DatabaseEngines.SqlServer ? await _explorer.GetRelationshipsAsync(connection) : await NativeCatalog.RelationshipsAsync(target.Engine, connection, HttpContext.RequestAborted),
                "database.describe_object" => await DescribeObjectAsync(target.Engine, connection, arguments),
                "database.query_readonly" => await QueryAsync(target.Engine, connection, arguments),
                _ => null
            };
            return payload is null ? ToolError($"Unknown tool '{name}'.") : ToolResult(payload);
            }
            catch (Exception ex) when (target.Engine != DatabaseEngines.SqlServer && ex is not (UnauthorizedAccessException or OperationCanceledException))
            {
                return ToolError(NativeCatalog.Failure);
            }
        }
        catch (ArgumentException exception) { return ToolError(exception.Message); }
        catch (Exception exception) { return ToolError($"Database exploration failed: {exception.Message}"); }
    }

    private async Task<IReadOnlyList<object>> ListToolsAsync()
    {
        var tools = new List<object>(Tools);
        if ((await _authorization.AuthorizeAsync(User, "CanApprove")).Succeeded)
            tools.Add(DiagnosticTool(PollingTool, "Shows active Git Sync runs and outcomes in the last 24 hours for the selected workspace and visible environments."));
        if (_workspace.IsAdministrator)
            tools.Add(DiagnosticTool(CheckoutTool, "Shows the API build and estimated disk use of legacy and current Git Sync checkouts on this host."));
        return tools;
    }

    private async Task<object> CallDiagnosticsAsync(string name, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Undefined && (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Any()))
            return ToolError("This diagnostic accepts no arguments.");

        var ct = HttpContext.RequestAborted;
        if (name == CheckoutTool)
        {
            if (!_workspace.IsAdministrator) return ToolError("Host checkout diagnostics require platform administrator access.");
            return ToolResult(SchemaPollingDiagnostics.ReadCheckoutStorage(_configuration, ct));
        }

        if (!(await _authorization.AuthorizeAsync(User, "CanApprove")).Succeeded)
            return ToolError("Git Sync diagnostics require Windows approver access.");
        return ToolResult(await SchemaPollingDiagnostics.ReadRunsAsync(_db, ct));
    }

    private async Task<object> DescribeObjectAsync(string engine, string connection, JsonElement arguments)
    {
        var schema = GetString(arguments, "schema");
        var objectName = GetString(arguments, "name");
        if (!IsObjectName(schema) || !IsObjectName(objectName)) throw new ArgumentException("schema and name are required and may be at most 128 characters.");
        return (engine == DatabaseEngines.SqlServer
            ? await _explorer.GetObjectAsync(connection, schema!, objectName!)
            : await NativeCatalog.ObjectAsync(engine, connection, schema!, objectName!, HttpContext.RequestAborted))
            ?? throw new ArgumentException("Object was not found.");
    }

    private async Task<object> QueryAsync(string engine, string connection, JsonElement arguments)
    {
        var sql = GetString(arguments, "sql");
        if (engine != DatabaseEngines.SqlServer)
            return await NativeQuery.ReadAsync(engine, connection, sql ?? "", HttpContext.RequestAborted);
        if (!ReadOnlySqlGuard.TryValidate(sql, out var error)) throw new ArgumentException(error);
        var query = await _sql.ExecuteQueryAsync(connection, sql!);
        return new QueryResultView(query.Columns, query.Rows.ToArray(), query.Rows.Count, query.Truncated);
    }

    private static object ToolResult(object payload) => new
    {
        content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, JsonOptions) } },
        isError = false
    };

    private static object ToolError(string message) => new
    {
        content = new[] { new { type = "text", text = message } },
        isError = true
    };

    private JsonResult JsonRpcError(JsonElement id, int code, string message) => new(new
    {
        jsonrpc = "2.0", id = ResponseId(id), error = new { code, message }
    });

    private static object? ResponseId(JsonElement id) => id.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : id;
    private static string? GetString(JsonElement element, string property) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool IsObjectName(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;

    private static object DiagnosticTool(string name, string description) => new
    {
        name,
        description,
        inputSchema = new { type = "object", properties = new { }, additionalProperties = false },
        annotations = new { readOnlyHint = true }
    };

    private static readonly object[] Tools =
    {
        Tool("database.list_targets", "Lists registered database targets. Connection strings are never returned.", false, false),
        Tool("database.list_catalog", "Lists user tables, views, procedures, and functions for a registered database target.", true, false),
        Tool("database.list_relationships", "Lists explicit foreign-key column relationships for a registered database target.", true, false),
        Tool("database.describe_object", "Returns a table, view, procedure, or function definition, columns, and parameters.", true, true, "schema", "name"),
        Tool("database.query_readonly", "Runs one guarded read-only SELECT or WITH query and returns all result rows.", true, true, "sql")
    };

    private static object Tool(string name, string description, bool targetRequired, bool additionalArguments, params string[] required)
    {
        var properties = new Dictionary<string, object>();
        if (targetRequired) properties["targetId"] = new { type = "string", format = "uuid", description = "ID returned by database.list_targets." };
        foreach (var argument in required)
            properties[argument] = new { type = "string" };
        return new
        {
            name,
            description,
            inputSchema = new
            {
                type = "object",
                properties,
                required = (targetRequired ? new[] { "targetId" } : Array.Empty<string>()).Concat(required).ToArray(),
                additionalProperties = additionalArguments
            }
        };
    }

    public sealed record McpJsonRpcRequest(string Jsonrpc, string Method, JsonElement Params, JsonElement Id);
}
