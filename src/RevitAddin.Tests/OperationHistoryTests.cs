using System.Text.Json.Nodes;
using RevitMCPAddin.Server;
using Xunit;

namespace RevitMCPAddin.Tests;

public class OperationHistoryTests
{
    [Fact]
    public void Completed_results_are_bounded_and_pending_ids_are_reserved()
    {
        var history = new OperationHistory();
        Assert.True(history.Begin("pending"));
        Assert.False(history.Begin("pending"));
        Assert.Null(history.Get("pending"));
        for (int i = 0; i <= 200; i++)
        {
            var id = i.ToString();
            Assert.True(history.Begin(id));
            history.Finish(id, new JsonObject { ["number"] = i });
        }
        Assert.Null(history.Get("0"));
        Assert.Equal(1, history.Get("1")!["number"]!.GetValue<int>());
        Assert.False(history.Begin("200"));
        history.Finish("pending", null);
        Assert.True(history.Begin("pending"));
    }

    [Theory]
    [InlineData("expired", 408)]
    [InlineData("document_changed", 409)]
    public void Refusals_are_distinct(string code, int status)
    {
        var result = new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = code } };
        Assert.Equal(status, McpHttpServer.StatusForResult(result));
    }
}
