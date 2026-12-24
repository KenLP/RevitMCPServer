using System.Text.Json.Nodes;
using Xunit;

namespace RevitMCPAddin.Tests;

public class OperationOutcomeTests
{
    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData(true, "preview")]
    [InlineData(false, "partial")]
    public void Partial_steps_are_reported_without_changing_ok(bool preview, string expected)
    {
        var result = Parse("""{"ok":true,"hadFailures":true,"results":[{"ok":true},{"ok":false},{"ok":true,"data":{"partialFailure":true}}]}""");
        Assert.False(OperationOutcome.CanApprove(result));
        OperationOutcome.Annotate(result, true, preview);
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal(expected, result["outcome"]!.GetValue<string>());
        Assert.Equal("[1,2]", result["failedSteps"]!.ToJsonString());
    }

    [Fact]
    public void Failed_previews_cannot_be_approved()
    {
        Assert.False(OperationOutcome.CanApprove(Parse("""{"ok":true,"hadFailures":true}""")));
        Assert.False(OperationOutcome.CanApprove(Parse("""{"ok":false}""")));
        Assert.True(OperationOutcome.CanApprove(Parse("""{"ok":true,"results":[{"ok":true}]}""")));
        var single = Parse("""{"ok":true,"data":{"partialFailure":true}}""");
        Assert.False(OperationOutcome.CanApprove(single));
        OperationOutcome.Annotate(single, false, false);
        Assert.Equal("partial", single["outcome"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("verify_failed", true, "rolled_back")]
    [InlineData("verify_failed", false, "committed")]
    [InlineData("create_failed", false, "unknown")]
    [InlineData("save_failed", false, "unknown")]
    [InlineData("close_failed", false, "unknown")]
    [InlineData("open_failed", false, "unknown")]
    [InlineData("export_failed", false, "unknown")]
    [InlineData("unsaved_changes", false, "not_run")]
    [InlineData("expired", true, "not_run")]
    [InlineData("dispatch_failed", false, "unknown")]
    [InlineData("batch_aborted", true, "rolled_back")]
    public void Errors_do_not_imply_a_safe_retry(string code, bool batch, string expected)
    {
        var result = Commands.JsonResult.Error(code, "example");
        OperationOutcome.Annotate(result, batch, false);
        Assert.Equal(expected, result["outcome"]!.GetValue<string>());
        Assert.Equal(batch, result.ContainsKey("failedSteps"));
    }

    [Theory]
    [InlineData("""{"failed":1}""")]
    [InlineData("""{"results":[{"ok":false}]}""")]
    [InlineData("""{"targets":[{"ok":true,"failures":[{}]}]}""")]
    public void Item_failures_apply_to_single_and_batch(string data)
    {
        var single = new JsonObject { ["ok"] = true, ["data"] = Parse(data) };
        Assert.False(OperationOutcome.CanApprove(single));
        OperationOutcome.Annotate(single, false, false);
        Assert.Equal("partial", single["outcome"]!.GetValue<string>());
        var batch = new JsonObject { ["ok"] = true, ["results"] = new JsonArray(single) };
        OperationOutcome.Annotate(batch, true, false);
        Assert.Equal("[0]", batch["failedSteps"]!.ToJsonString());
    }

    [Fact]
    public void Read_only_batches_keep_the_existing_nested_shape()
    {
        var result = Parse("""{"ok":true,"data":{"results":[{"ok":false},{"ok":true}]}}""");
        OperationOutcome.Annotate(result, true, false);
        Assert.Equal("[0]", result["failedSteps"]!.ToJsonString());
        Assert.NotNull(result["data"]!["results"]);
    }
}
