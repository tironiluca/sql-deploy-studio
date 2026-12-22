using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class QueryParameterTests
{
    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void ValuesAreBoundAndIdentifierComponentsAreQuotedWithoutRewritingValues()
    {
        const string payload = "O'Brien'; SELECT 999 --";
        var (sql, values) = QuerySqlParameters.Bind("SELECT @text FROM {{schema}}.{{table}} WHERE Id = @id",
            [new("text", "NVarChar"), new("schema", "NVarChar", Identifier:true), new("table", "NVarChar", Identifier:true), new("id", "Int")],
            new() { ["text"] = Json(payload), ["schema"] = Json("dbo"), ["table"] = Json("Odd]Name"), ["id"] = Json("42") });
        Assert.Equal("SELECT @text FROM [dbo].[Odd]]Name] WHERE Id = @id", sql);
        Assert.DoesNotContain(payload, sql);
        Assert.Equal(payload, TypedSqlParameters.Create(values[0]).Value);
        Assert.Equal(SqlDbType.NVarChar, TypedSqlParameters.Create(values[0]).SqlDbType);
        Assert.Equal(42, TypedSqlParameters.Create(values[1]).Value);
    }

    [Theory]
    [InlineData("Int", "2147483647")]
    [InlineData("BigInt", "9223372036854775807")]
    [InlineData("Decimal", "123456789.125")]
    [InlineData("Bit", "true")]
    [InlineData("NVarChar", "some text")]
    [InlineData("UniqueIdentifier", "00112233-4455-6677-8899-aabbccddeeff")]
    [InlineData("DateTime2", "2026-10-19T12:00:00")]
    public void SupportedTypesProduceTypedSqlParameters(string type, string value)
    {
        var (_, values) = QuerySqlParameters.Bind("SELECT @value", [new("value", type)], new() { ["value"] = Json(value) });
        Assert.Equal(Enum.Parse<SqlDbType>(type), TypedSqlParameters.Create(Assert.Single(values)).SqlDbType);
    }

    // Without SQL Server: a value is refused unless it can be used exactly as entered.
    [Theory]
    [InlineData("Decimal", "1,5", null)]
    [InlineData("Decimal", "1,234.5", null)]
    [InlineData("Decimal", "5-", null)]
    [InlineData("Decimal", "1.2345678901234567890123456789012", null)]
    [InlineData("Decimal", "79228162514264337593543950336", null)]
    [InlineData("Decimal", " -0012.500 ", "-12.500")]
    [InlineData("Decimal", "0.0000000000000000000000000000000", "0.0000000000000000000000000000")]
    [InlineData("Decimal", ".5", "0.5")]
    [InlineData("DateTime2", "03/04/2026", null)]
    [InlineData("DateTime2", "12:30", null)]
    [InlineData("DateTime2", "October 2026", null)]
    [InlineData("DateTime2", "2026-10-19T12:00:00+02:00", null)]
    [InlineData("DateTime2", "2026-10-19Z", null)]
    [InlineData("DateTime2", "2026-10-19T12:00:00.12345678", null)]
    [InlineData("DateTime2", "2026-10-19 12:00:00.1234567", "2026-10-19T12:00:00.1234567")]
    [InlineData("DateTime2", "2026-10-19T12:00Z", "2026-10-19T12:00:00.0000000Z")]
    public void AmbiguousNumbersAndDatesAreRefusedInsteadOfGuessed(string type, string value, string? expected)
    {
        var bind = () => TypedSqlParameters.Create(Assert.Single(QuerySqlParameters.Bind("SELECT @value", [new("value", type)], new() { ["value"] = Json(value) }).Values)).Value;
        if (expected is null) Assert.Contains("for example", Assert.Throws<InvalidOperationException>(bind).Message);
        else Assert.Equal(expected, bind() is DateTime date ? date.ToString("O") : ((decimal)bind()).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // A deployment applied before the stricter rule must still be able to run its Down script and checks.
    [Fact]
    public void ValuesFrozenEarlierKeepTheirMeaningAndCannotBeEnteredAgain()
    {
        foreach (var (type, value, meaning) in new (string, string, object)[] { ("Decimal", "1,5", 15m), ("DateTime2", "03/04/2026", new DateTime(2026, 3, 4)) })
        {
            Assert.Equal(meaning, TypedSqlParameters.Create(new("value", type, Json(value))).Value);
            var assertion = new ReleaseAssertion("a", "Post", "SELECT 1", "Scalar", type, Expected: value);
            Assert.Equal("Passed", ValidationGateService.CompareScalar(meaning, assertion).Status);
            Assert.Throws<FormatException>(() => ValidationGateService.ValidateExpected(assertion));
            Assert.Throws<InvalidOperationException>(() => TypedSqlParameters.Bind([new("value", type)], new() { ["value"] = Json(value) }));
            CreateCloneJobRequest Clone(string filter) => new(Guid.NewGuid(), Guid.NewGuid(), [new("dbo", "T")], [new("dbo", "T", "C", "Equal", type, Json(filter))], [], DateTime.UtcNow.AddDays(1), true);
            CloneCopyRules.Validate(Clone(type == "Decimal" ? "1.5" : "2026-03-04"));
            Assert.Throws<InvalidOperationException>(() => CloneCopyRules.Validate(Clone(value)));
        }
    }

    [Theory]
    [InlineData("SELECT {{missing}}")]
    [InlineData("SELECT {{bad")]
    [InlineData("SELECT bad}}")]
    [InlineData("SELECT '{{table}}'")]
    [InlineData("SELECT [{{table}}]")]
    [InlineData("SELECT \"{{table}}\"")]
    [InlineData("SELECT 1 -- {{table}}")]
    [InlineData("SELECT 1 /* {{table}} */")]
    [InlineData("SELECT @table")]
    public void UnresolvedAndIncorrectlyQuotedPlaceholdersAreRejected(string sql)
        => Assert.Throws<InvalidOperationException>(() => QuerySqlParameters.ValidateTemplate(sql, [new("table", "NVarChar", Identifier:true)]));

    [Fact]
    public void OnlyRealParameterReferencesAreExamined()
    {
        QuerySqlParameters.ValidateTemplate("SELECT '@missing', 'it''s @text', [@column], [escaped]]@column], \"@name\", @@ROWCOUNT /* @ignore /* nested */ @ignore */ -- @ignore", []);
        var (_, values) = QuerySqlParameters.Bind("SELECT @VALUE", [new("value", "Int", Required:false)], null);
        Assert.Equal(DBNull.Value, TypedSqlParameters.Create(Assert.Single(values)).Value);
    }

    [Theory]
    [InlineData("SELECT '{\"a\": {\"b\": 1}}' -- {\"RETURN\": {...}, \"item\": {...}}")]
    [InlineData("/* {\"item\": {...}} */ SELECT JSON_QUERY(N'{\"item\": {\"MATNR\": \"1\"}}', '$.item')")]
    [InlineData("SELECT '{{text}}' /* {{ }} */")]
    public void BracesInStringsAndCommentsAreText(string script)
    {
        var (sql, values) = QuerySqlParameters.Bind(script, [], null);
        Assert.Equal(script, sql);
        Assert.Empty(values);
    }

    [Theory]
    [InlineData("DECLARE @n int = 1; SELECT @n;")]
    [InlineData("CREATE PROCEDURE dbo.Example @input int, @output int OUTPUT AS SET @output = @input;")]
    [InlineData("DECLARE @answer int; EXEC dbo.Example @input = @value, @output = @answer OUTPUT; SELECT @answer;")]
    [InlineData("BEGIN TRY BEGIN TRAN; SELECT @@TRANCOUNT; COMMIT; END TRY BEGIN CATCH IF @@TRANCOUNT > 0 ROLLBACK; THROW; END CATCH;")]
    public void ScriptVariablesAndProcedureArgumentsAreLeftToSqlServer(string script)
    {
        var (sql, values) = QuerySqlParameters.Bind(script, [], null);
        Assert.Equal(script, sql);
        Assert.Empty(values);
    }

    [Fact]
    public void ReadOnlyGuardChecksStatementsWithoutMistakingParameterOrIdentifierNamesForCommands()
    {
        var (sql, _) = QuerySqlParameters.Bind("SELECT @update FROM {{table}}", [new("update","Int"),new("table","NVarChar",Identifier:true)],
            new() { ["update"]=Json(1),["table"]=Json("DROP; Odd]Name") });
        Assert.True(ReadOnlySqlGuard.TryValidate(sql,out _));
        Assert.False(ReadOnlySqlGuard.TryValidate(sql+"; DELETE FROM Users",out _));
        Assert.False(ReadOnlySqlGuard.TryValidate("SELECT [escaped]]name] INTO [copy] FROM [source]",out _));
        Assert.False(ReadOnlySqlGuard.TryValidate("SELECT \"column\" FROM \"table\"; EXEC [danger]",out _));
    }

    [Fact]
    public void InvalidDefinitionsTypesMissingRequiredValuesAndExtraInputsAreRejected()
    {
        ReleaseParameter[][] invalid = [[new("n", "Int"),new("N", "Int")], [new("bad-name", "Int")], [new("n\n", "Int")], [new("value", "Xml")], [new("table", "Int", Identifier:true)], [null!]];
        foreach (var definitions in invalid) Assert.Throws<InvalidOperationException>(()=>QuerySqlParameters.ValidateTemplate("SELECT 1", definitions));
        foreach (var values in new Dictionary<string,JsonElement>?[] {null, new(), new() { ["n"]=Json(null) }, new() { ["n"]=Json("2147483648") }, new() { ["n"]=Json("text") },new() { ["n"]=Json(1),["extra"]=Json(2) }})
            Assert.Throws<InvalidOperationException>(()=>QuerySqlParameters.Bind("SELECT @n", [new("n","Int")], values));
        Assert.Throws<InvalidOperationException>(()=>QuerySqlParameters.Bind("SELECT {{table}}", [new("table","NVarChar",Identifier:true)], new() { ["table"]=Json("") }));
    }

    [Fact]
    public async Task InvalidParametersAreRejectedBeforeTargetOrCredentialResolution()
    {
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var controller = new QueriesController(db, TestAppDb.NewCrypto(), new SqlExecutor());
        Assert.IsType<BadRequestObjectResult>(await controller.Run(new([Guid.NewGuid()], "SELECT @n", ParameterDefinitions:[new("n","Int")],Parameters:new() { ["n"]=Json("invalid") })));
        Assert.IsType<BadRequestObjectResult>(await controller.Run(new([Guid.NewGuid()], "SELECT {{missing}}")));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task SqlServerExecutesTypedValuesAndQuotedIdentifiers()
    {
        var configured = SqlServerQualification.Connection;
        var (sql, values) = QuerySqlParameters.Bind("SELECT @text AS {{column}}, @number AS Number, @nullable AS Optional",
            [new("text","NVarChar"),new("column","NVarChar",Identifier:true),new("number","Decimal"),new("nullable","Int",Required:false)],
            new() { ["text"]=Json("O'Brien'; DROP TABLE Users --"),["column"]=Json("Odd]Name"),["number"]=Json("123.45") });
        var result = await new SqlExecutor().ExecuteQueryAsync(configured, sql, values);
        Assert.Equal("Odd]Name", result.Columns[0]);
        Assert.Equal(new object?[] { "O'Brien'; DROP TABLE Users --",123.45m,null }, Assert.Single(result.Rows));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task SqlServerRoundTripsEverySupportedScalarTypeAndExplicitNull()
    {
        await using var database = await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var date = new DateTime(2026, 10, 19, 12, 0, 0, DateTimeKind.Unspecified);
        var (sql, values) = QuerySqlParameters.Bind(
            "SELECT @int AS IntValue, @big AS BigValue, @decimal AS DecimalValue, @flag AS FlagValue, @text AS TextValue, @guid AS GuidValue, @date AS DateValue, @missing AS MissingValue",
            [new("int","Int"),new("big","BigInt"),new("decimal","Decimal"),new("flag","Bit"),new("text","NVarChar"),
             new("guid","UniqueIdentifier"),new("date","DateTime2"),new("missing","NVarChar",Required:false)],
            new() { ["int"]=Json(int.MaxValue.ToString()),["big"]=Json(long.MaxValue.ToString()),["decimal"]=Json("123456789.125"),
                ["flag"]=Json("true"),["text"]=Json("Unicode café 日本"),["guid"]=Json(id.ToString()),["date"]=Json(date.ToString("O")),["missing"]=Json(null) });
        var result = await new SqlExecutor().ExecuteQueryAsync(database.ConnectionString, sql, values);
        Assert.Equal(new object?[] { int.MaxValue, long.MaxValue, 123456789.125m, true, "Unicode café 日本", id, date, null }, Assert.Single(result.Rows));
    }

}
