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
        Assert.Equal(202, history.Lookup("pending").Status);
        for (int i = 0; i <= 200; i++)
        {
            var id = i.ToString();
            Assert.True(history.Begin(id));
            history.Finish(id, new JsonObject { ["number"] = i });
        }
        Assert.Equal(404, history.Lookup("0").Status);
        Assert.Equal(200, history.Lookup("1").Status);
        Assert.Equal(1, history.Lookup("1").Result!["number"]!.GetValue<int>());
        Assert.False(history.Begin("200"));
        history.Finish("pending", null);
        Assert.Equal(404, history.Lookup("pending").Status);
        Assert.True(history.Begin("pending"));
    }

    [Fact]
    public void Document_binding_does_not_change_approval_or_execution_kind()
    {
        Commands.IRevitCommand[] bound = {
            new Commands.SaveDocumentCommand(), new Commands.SaveAsCommand(), new Commands.ExportIfcCommand()
        };
        Assert.All(bound, cmd => {
            Assert.True(cmd.RequiresSameDocument);
            Assert.Equal(Commands.ExecutionKind.UiAction, cmd.Execution);
        });
        Assert.True(((Commands.IRevitCommand)new Commands.ExportViewPdfCommand()).RequiresSameDocument);
        Assert.True(((Commands.IRevitCommand)new Commands.CreateLevelCommand()).RequiresSameDocument);
        Commands.IRevitCommand[] byPath = {
            new Commands.OpenDocumentCommand(), new Commands.NewDocumentCommand(), new Commands.CloseDocumentCommand()
        };
        Assert.All(byPath, cmd => Assert.False(cmd.RequiresSameDocument));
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
