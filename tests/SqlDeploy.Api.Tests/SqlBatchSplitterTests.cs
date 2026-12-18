using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SqlBatchSplitterTests
{
    [Fact]
    public void ScriptWithoutGoIsASingleBatch()
    {
        var batches = SqlBatchSplitter.Split("SELECT 1;\nSELECT 2;");

        Assert.Equal(["SELECT 1;\nSELECT 2;\n"], batches);
    }

    [Fact]
    public void CreateFunctionScriptSplitsIntoOneBatchPerGoSeparatedBlock()
    {
        const string script = """
            SET ANSI_NULLS ON
            GO
            SET QUOTED_IDENTIFIER ON
            GO

            CREATE OR ALTER FUNCTION [dbo].[NFN_X] (@IDS nvarchar(max))
            returns table AS

                -- comment between AS and RETURN

                return (
                    WITH C AS (SELECT ID FROM OPENJSON(@IDS) WITH (ID int '$'))
                    SELECT * FROM C
                )
            GO
            """;

        var batches = SqlBatchSplitter.Split(script);

        Assert.Equal(3, batches.Count);
        Assert.Equal("SET ANSI_NULLS ON", batches[0].Trim());
        Assert.Equal("SET QUOTED_IDENTIFIER ON", batches[1].Trim());
        Assert.StartsWith("CREATE OR ALTER FUNCTION", batches[2].Trim());
        Assert.DoesNotContain(batches, b => b.Contains("GO"));
    }

    [Theory]
    [InlineData("GO")]
    [InlineData("go")]
    [InlineData("  Go  ")]
    [InlineData("GO -- end of batch")]
    [InlineData("GO\r")]
    public void SeparatorIsCaseInsensitiveAndTolerantOfWhitespaceAndTrailingComment(string separator)
    {
        var batches = SqlBatchSplitter.Split($"SELECT 1;\n{separator}\nSELECT 2;");

        Assert.Equal(["SELECT 1;", "SELECT 2;"], batches.Select(b => b.Trim()));
    }

    [Theory]
    [InlineData("GOTO done")]
    [InlineData("GO;")]
    [InlineData("SELECT 1 GO")]
    [InlineData("-- GO")]
    public void OnlyALineHoldingJustGoIsASeparator(string line)
    {
        var batches = SqlBatchSplitter.Split($"SELECT 1;\n{line}\nSELECT 2;");

        Assert.Single(batches);
    }

    [Fact]
    public void GoInsideABlockCommentOrStringLiteralIsNotASeparator()
    {
        const string script = "/*\nGO\n*/\nSELECT 'a\nGO\nb';\nSELECT [odd\nGO\nname];";

        Assert.Single(SqlBatchSplitter.Split(script));
    }

    [Fact]
    public void QuotesInsideLineCommentsDoNotLeakIntoTheNextLine()
    {
        var batches = SqlBatchSplitter.Split("-- don't break\nSELECT 1;\nGO\nSELECT 2;");

        Assert.Equal(2, batches.Count);
    }

    [Fact]
    public void EscapedQuotesDoNotEndALiteralEarly()
    {
        var batches = SqlBatchSplitter.Split("SELECT 'it''s\nGO\nstill text';\nGO\nSELECT 2;");

        Assert.Equal(2, batches.Count);
        Assert.Contains("still text", batches[0]);
    }

    [Fact]
    public void RepeatCountRunsTheBatchThatManyTimes()
    {
        var batches = SqlBatchSplitter.Split("INSERT INTO t DEFAULT VALUES;\nGO 3\nSELECT 1;");

        Assert.Equal(4, batches.Count);
        Assert.Equal(3, batches.Count(b => b.Contains("INSERT")));
    }

    [Fact]
    public void EmptyBatchesAreDropped()
    {
        var batches = SqlBatchSplitter.Split("GO\n\nGO\nSELECT 1;\nGO\nGO\n");

        Assert.Equal(["SELECT 1;"], batches.Select(b => b.Trim()));
    }

    [Fact]
    public void CrLfLineEndingsAreKeptInsideBatches()
    {
        var batches = SqlBatchSplitter.Split("SELECT 1;\r\nGO\r\nSELECT 2;\r\n");

        Assert.Equal(["SELECT 1;\r\n", "SELECT 2;\r\n"], batches);
    }
}
