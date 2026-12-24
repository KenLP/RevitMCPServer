using System.Text.Json.Nodes;

namespace RevitMCPAddin;

/// <summary>Summarize the outer operation without changing the legacy success or retry signals.</summary>
public static class OperationOutcome
{
    private static bool Flag(JsonObject? obj, string name) =>
        obj?[name] is JsonValue value && value.TryGetValue<bool>(out var b) && b;

    private static bool ItemFailed(JsonObject item) =>
        (item["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var success) && !success) ||
        item["failures"] is JsonArray { Count: > 0 };

    private static bool Partial(JsonObject? data) =>
        Flag(data, "partialFailure") || Flag(data, "wouldFail") ||
        (data?["failed"] is JsonValue count && count.TryGetValue<int>(out var n) && n > 0) ||
        (data?["results"] is JsonArray items && items.OfType<JsonObject>().Any(ItemFailed)) ||
        (data?["targets"] is JsonArray targets && targets.OfType<JsonObject>().Any(ItemFailed));

    private static bool Failed(JsonObject step) =>
        !Flag(step, "ok") || Partial(step["data"] as JsonObject);

    public static bool CanApprove(JsonObject result) =>
        !Failed(result) && !Flag(result, "hadFailures") && FailedSteps(result).Count == 0;

    private static JsonArray FailedSteps(JsonObject result)
    {
        var failed = new JsonArray();
        var steps = result["results"] as JsonArray ?? (result["data"] as JsonObject)?["results"] as JsonArray;
        if (steps is null) return failed;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonObject step) continue;
            var verify = (step["data"] as JsonObject)?["verify"] as JsonObject;
            if (Failed(step) || (verify?["status"] is JsonValue v && v.TryGetValue<string>(out var s) && s == "failed"))
                failed.Add(i);
        }
        return failed;
    }

    public static void Annotate(JsonObject result, bool batch, bool preview)
    {
        var failed = batch ? FailedSteps(result) : new JsonArray();
        if (batch) result["failedSteps"] = failed;
        if (result.ContainsKey("outcome")) return;
        var code = (result["error"] as JsonObject)?["code"]?.GetValue<string>();
        var partial = failed.Count > 0 || Flag(result, "hadFailures") ||
            Partial(result["data"] as JsonObject);
        result["outcome"] = code switch
        {
            "commit_failed" or "batch_aborted" => "rolled_back",
            "verify_failed" => batch ? "rolled_back" : "committed",
            "command_failed" or "dispatch_failed" or "internal" or "create_failed" or
            "save_failed" or "close_failed" or "export_failed" or "open_failed" => "unknown",
            _ when !Flag(result, "ok") => "not_run",
            _ when preview => "preview",
            _ when partial => "partial",
            _ => "committed",
        };
    }
}
