using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace RevitMCPAddin.Server;

/// <summary>Session-local. Do not retain request bodies or write operation results to disk.</summary>
internal sealed class OperationHistory
{
    private readonly Dictionary<string, JsonObject> _completed = new();
    private readonly HashSet<string> _pending = new();
    private readonly Queue<string> _order = new();

    public bool Begin(string id)
    {
        lock (_completed) return !_completed.ContainsKey(id) && _pending.Add(id);
    }

    public void Finish(string id, JsonObject? result)
    {
        lock (_completed)
        {
            _pending.Remove(id);
            if (result is null) return;
            _completed.Add(id, result);
            _order.Enqueue(id);
            if (_order.Count > 200) _completed.Remove(_order.Dequeue());
        }
    }

    // One snapshot: completion must never race a pair of separate pending / result checks.
    public (int Status, JsonObject Result) Lookup(string id)
    {
        lock (_completed)
        {
            if (_completed.TryGetValue(id, out var result)) return (200, result);
            if (_pending.Contains(id))
                return (202, new JsonObject { ["status"] = "pending", ["requestId"] = id });
            var missing = Commands.JsonResult.Error("not_found", "No retained result. Check the model before retrying.");
            missing["outcome"] = "unknown";
            return (404, missing);
        }
    }
}
