using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCPAddin.Commands;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("RevitMCPAddin.Tests")]

namespace RevitMCPAddin.Server;

/// <summary>
/// Tiny HttpListener-based JSON-RPC-ish server that runs inside the Revit
/// process.
///
///   POST /mcp           — single command  (supports ?dryRun=true)
///   POST /mcp/batch     — batch command   (supports ?dryRun=true or body.dryRun)
///   GET  /health
///   GET  /commands       — list every registered command + isReadOnly + riskLevel
///   GET  /dialogs        — dialogs Revit showed under revit-mcp-dialog-policy.json (?since=seq)
///
/// Every response uses the envelope:
///   { ok: bool, data?: ..., error?: { code, message, type? } }
/// Bound to 127.0.0.1 only.
///
/// Auth: when an auth token is configured, every request must carry
///   Authorization: Bearer &lt;token&gt;
/// Health endpoint is exempt from auth so clients can detect the addin.
/// </summary>
public sealed class McpHttpServer
{
    // ── Limits / backpressure ────────────────────────────────────────────────
    private const long MaxRequestBytes = 1_048_576; // 1 MB request body cap
    private const int  MaxBatchSteps   = 200;        // steps per batch cap
    private const int  MaxInFlight     = 32;         // concurrent /mcp requests cap

    private readonly int _port;
    private readonly RevitMCPExternalEventHandler _handler;
    private readonly OperationHistory _operations = new();
    private readonly string? _authToken;
    private readonly AuditLog? _audit;
    private readonly DialogMonitor? _dialogs;
    private readonly HttpListener _listener = new();
    private readonly ServerMetrics _metrics = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public McpHttpServer(int port, RevitMCPExternalEventHandler handler, string? authToken = null,
        AuditLog? audit = null, DialogMonitor? dialogs = null)
    {
        _port = port;
        _handler = handler;
        _authToken = authToken;
        _audit = audit;
        _dialogs = dialogs;
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
    }

    /// <summary>The auth token in effect (null = auth disabled).</summary>
    public string? AuthToken => _authToken;

    public void Start()
    {
        _listener.Start();
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }

            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            var request = ctx.Request;
            var response = ctx.Response;
            response.ContentType = "application/json; charset=utf-8";

            var path = request.Url?.AbsolutePath ?? "";
            var method = request.HttpMethod;

            // Correlation id: honour a client-supplied X-Request-Id, else mint one.
            // Echoed on the response and threaded into the request log.
            var requestId = request.Headers["X-Request-Id"];
            if (string.IsNullOrWhiteSpace(requestId))
                requestId = Guid.NewGuid().ToString("N").Substring(0, 12);
            try { response.Headers["X-Request-Id"] = requestId; } catch { }

            // Health endpoint is auth-exempt so clients can detect the addin AND
            // verify its capability without a token. version/git/build come from
            // the compiled assembly (see BuildInfo), and commandCount +
            // capabilityHash come from the live registry — so a build can't report
            // a version that outranks the command surface it actually ships.
            if (method == "GET" && path == "/health")
            {
                var names = _handler.Registry.Names as ICollection<string>
                            ?? _handler.Registry.Names.ToList();
                await WriteJsonAsync(response, 200, new JsonObject
                {
                    ["ok"] = true,
                    ["service"] = "revit-mcp-addin",
                    ["version"] = BuildInfo.Version,
                    ["gitCommit"] = BuildInfo.GitCommit,
                    ["gitBranch"] = BuildInfo.GitBranch,
                    ["gitState"] = BuildInfo.GitState,
                    ["buildTimestampUtc"] = BuildInfo.BuildTimestampUtc,
                    ["commandCount"] = names.Count,
                    // Built-in vs opt-in pack commands. Pack names and files are NOT listed here
                    // (this endpoint is auth-exempt); GET /commands carries the detail.
                    ["builtinCommandCount"] = names.Count - _handler.Registry.PackCommandCount,
                    ["packCommandCount"] = _handler.Registry.PackCommandCount,
                    ["capabilityHash"] = BuildInfo.CapabilityHash(names),
                    ["authEnabled"] = _authToken is not null,
                    ["access"] = _handler.ReadOnly ? "read_only" : "read_write",
                    // "preview_required": model writes need the approvalToken from a dry-run first.
                    ["mutationMode"] = _handler.MutationMode == MutationMode.PreviewRequired ? "preview_required" : "direct",
                    ["deleteSideEffects"] = _handler.ConfirmDeletes ? "confirm" : "report",
                    // Audit write failures never fail a command; this is where they show up.
                    ["audit"] = new JsonObject
                    {
                        ["enabled"] = _audit?.Enabled ?? false,
                        ["lastError"] = _audit?.LastError,
                    },
                }).ConfigureAwait(false);
                return;
            }

            // Auth check for all other endpoints.
            if (!CheckAuth(request, response))
            {
                await WriteJsonAsync(response, 401,
                    JsonResult.Error("unauthorized",
                        "Missing or invalid Authorization header. Expected: Bearer <token>"))
                    .ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path.StartsWith("/operations/", StringComparison.Ordinal))
            {
                if (_authToken is null)
                {
                    await WriteJsonAsync(response, 403, JsonResult.Error("unauthorized", "Operation lookup requires authentication."));
                    return;
                }
                await WriteOperationLookupAsync(response, path, _operations);
                return;
            }

            if (method == "GET" && path == "/commands")
            {
                var arr = new JsonArray();
                foreach (var (name, isReadOnly, riskLevel, executionKind) in _handler.Registry.Describe())
                {
                    var item = new JsonObject
                    {
                        ["name"] = name,
                        ["isReadOnly"] = isReadOnly,
                        ["riskLevel"] = riskLevel,
                        ["executionKind"] = executionKind,
                    };
                    // Present only for pack commands, so the shape for built-ins is unchanged.
                    var pack = _handler.Registry.PackOf(name);
                    if (pack is not null) item["pack"] = pack;
                    arr.Add(item);
                }
                var data = new JsonObject
                {
                    ["count"] = arr.Count,
                    ["commands"] = arr,
                };
                if (_handler.Registry.Packs.Count > 0)
                {
                    var packs = new JsonArray();
                    foreach (var r in _handler.Registry.Packs)
                    {
                        packs.Add(new JsonObject
                        {
                            ["file"] = r.File,
                            ["commands"] = new JsonArray(r.Commands.Select(c => (JsonNode?)c).ToArray()),
                            ["skipped"] = new JsonArray(r.Skipped.Select(c => (JsonNode?)c).ToArray()),
                            ["error"] = r.Error,
                        });
                    }
                    data["packs"] = packs;
                }
                await WriteJsonAsync(response, 200, JsonResult.Success(data)).ConfigureAwait(false);
                return;
            }

            // Dialogs Revit showed (revit-mcp-dialog-policy.json). Answered on the listener thread,
            // so it works while Revit sits modal on the very dialog a caller is asking about.
            if (method == "GET" && path == "/dialogs")
            {
                long.TryParse(request.QueryString["since"], out var since);
                await WriteJsonAsync(response, 200, JsonResult.Success(DialogsSnapshot(_dialogs, since)))
                    .ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/stats")
            {
                await WriteJsonAsync(response, 200, JsonResult.Success(_metrics.Snapshot()))
                    .ConfigureAwait(false);
                return;
            }

            if (method == "POST" && (path == "/mcp" || path == "/mcp/batch"))
            {
                // Backpressure: shed load instead of unbounded queue growth.
                if (_metrics.InFlight >= MaxInFlight)
                {
                    _metrics.RecordRejected();
                    try { response.Headers["Retry-After"] = "1"; } catch { }
                    await WriteJsonAsync(response, 503,
                        JsonResult.Error("overloaded",
                            $"Server busy ({_metrics.InFlight} requests in flight). Retry shortly."))
                        .ConfigureAwait(false);
                    return;
                }

                long? deadline = null;
                if (request.Headers["X-MCP-Timeout-Ms"] is string raw)
                {
                    if (!int.TryParse(raw, out var ms) || ms <= 0)
                    {
                        await WriteJsonAsync(response, 400, JsonResult.Error("bad_request", "Expected positive X-MCP-Timeout-Ms."));
                        return;
                    }
                    deadline = Environment.TickCount64 + ms;
                }
                if (!_operations.Begin(requestId))
                {
                    await WriteJsonAsync(response, 409, JsonResult.Error("duplicate_request", "Request ID already used. Look up the operation."));
                    return;
                }
                _metrics.IncInFlight();
                var sw = Stopwatch.StartNew();
                try
                {
                    var meta = new RequestMeta(requestId,
                        Header(request, "X-MCP-Client", 64), Header(request, "X-MCP-Trace", 128)) { DeadlineTicks = deadline };
                    if (path == "/mcp")
                        await HandleSingleAsync(request, response, meta).ConfigureAwait(false);
                    else
                        await HandleBatchAsync(request, response, meta).ConfigureAwait(false);
                }
                finally
                {
                    sw.Stop();
                    _operations.Finish(requestId, null);
                    _metrics.DecInFlight();
                    var ok = response.StatusCode == 200;
                    _metrics.Record(ok, sw.ElapsedMilliseconds);
                    RequestLog.Write(new JsonObject
                    {
                        ["ts"] = DateTime.Now.ToString("o"),
                        ["requestId"] = requestId,
                        ["method"] = method,
                        ["path"] = path,
                        ["status"] = response.StatusCode,
                        ["ok"] = ok,
                        ["durationMs"] = sw.ElapsedMilliseconds,
                        ["inFlight"] = _metrics.InFlight,
                    });
                }
                return;
            }

            await WriteJsonAsync(response, 404,
                JsonResult.Error("not_found", $"No route for {method} {path}"))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                await WriteJsonAsync(ctx.Response, 500,
                    JsonResult.Error("server_error", ex.Message, ex.GetType().FullName))
                    .ConfigureAwait(false);
            }
            catch { /* swallow */ }
        }
        finally
        {
            try { ctx.Response.OutputStream.Close(); } catch { }
        }
    }

    /// <summary>Returns true if auth passes (token matches or auth is disabled).</summary>
    private bool CheckAuth(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (_authToken is null) return true; // auth disabled

        var header = request.Headers["Authorization"];
        if (string.IsNullOrWhiteSpace(header)) return false;

        // Expect "Bearer <token>"
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var token = header.Substring(7).Trim();
        return string.Equals(token, _authToken, StringComparison.Ordinal);
    }

    /// <summary>Body of <c>GET /dialogs[?since=seq]</c>: the policy state plus recorded dialogs, oldest first.</summary>
    internal static JsonObject DialogsSnapshot(DialogMonitor? dialogs, long since)
    {
        var events = new JsonArray();
        if (dialogs is not null)
            foreach (var e in dialogs.Recent(since)) events.Add(e.ToJson());
        return new JsonObject
        {
            ["enabled"] = dialogs?.Enabled ?? false,
            ["rules"] = dialogs?.Settings.Rules.Count ?? 0,
            ["log"] = dialogs?.Settings.Log ?? false,
            ["lastError"] = dialogs?.LastError,
            ["dialogs"] = events,
        };
    }

    /// <summary>
    /// Map a result envelope to an HTTP status code.  Success → 200.  For
    /// failures, the error <c>code</c> determines the status so clients can
    /// distinguish user/client errors from genuine server faults.
    /// </summary>
    internal static int StatusForResult(JsonObject result)
    {
        if (result["ok"]?.GetValue<bool>() == true)
            return 200;

        var code = (result["error"] as JsonObject)?["code"]?.GetValue<string>();
        return code switch
        {
            "bad_request" or "bad_json"
              or "invalid_parameter" or "read_only_parameter"
              or "unsupported_view" or "invalid_chars"
              or "too_many_steps"
              or "wrong_element_type"                         => 400,
            "unauthorized"                        => 401,
            "not_signed_in" or "read_only"        => 403,
            "unknown_command" or "not_found"      => 404,
            "expired" or "timeout" or "cancelled"              => 408,
            "name_collision" or "system_family"
              or "ambiguous_selection"
              or "approval_mismatch" or "confirmation_required"
              or "not_supported" or "never_saved"
              or "unsaved_changes" or "document_changed" or "already_exists" or "active_document" => 409,
            "approval_required"                   => 428,
            "payload_too_large"                   => 413,
            "overloaded"                          => 503,
            // command_failed / step_failed / dispatch_failed / server_error /
            // batch_aborted and anything unrecognised fall through to 500.
            _                                     => 500,
        };
    }

    /// <summary>Parse dryRun from query string (?dryRun=true) or JSON body field.</summary>
    private static bool ParseDryRun(HttpListenerRequest request, JsonObject? body)
    {
        // Query string takes precedence
        var qs = request.QueryString["dryRun"];
        if (qs is not null)
            return string.Equals(qs, "true", StringComparison.OrdinalIgnoreCase);

        // Fall back to body field
        return body?["dryRun"]?.GetValue<bool>() ?? false;
    }

    /// <summary>
    /// Optional caller-supplied label for the audit log: trimmed, control characters removed, cut to
    /// <paramref name="max"/> characters. Absent or empty → null. Never rejects a request.
    /// </summary>
    internal static string? Header(HttpListenerRequest request, string name, int max) =>
        CleanHeader(request.Headers[name], max);

    /// <summary>
    /// The approval token of a write in preview_required mode: top-level <c>approvalToken</c> in the
    /// body, beside <c>dryRun</c> — never inside <c>params</c>, which the token is bound to.
    /// </summary>
    internal static RequestMeta WithApproval(RequestMeta meta, JsonObject body)
    {
        var raw = body["approvalToken"] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
        var token = CleanHeader(raw, 128);
        return token is null ? meta : meta with { ApprovalToken = token };
    }

    internal static string? CleanHeader(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = new string(raw!.Trim().Where(c => !char.IsControl(c)).ToArray());
        if (clean.Length == 0) return null;
        return clean.Length <= max ? clean : clean.Substring(0, max);
    }

    // Never retain pure reads (especially base64 view images) or previews.
    private bool RetainResult(string name) =>
        _handler.Registry.TryGet(name, out var command) && command is not null &&
        (!command.IsReadOnly || command.RequiresSameDocument);

    private async Task HandleSingleAsync(HttpListenerRequest request, HttpListenerResponse response,
        RequestMeta meta)
    {
        var envelope = await ReadJsonObjectAsync(request, response).ConfigureAwait(false);
        if (envelope is null) return;

        if (envelope["command"] is not JsonNode cmdNode)
        {
            await WriteJsonAsync(response, 400,
                JsonResult.Error("bad_request",
                    "Body must be a JSON object with a 'command' field."))
                .ConfigureAwait(false);
            return;
        }

        var commandName = cmdNode.GetValue<string>();
        var parameters = envelope["params"] as JsonObject;
        var dryRun = ParseDryRun(request, envelope);
        meta = WithApproval(meta, envelope);

        // "batch" is not a registered IRevitCommand — it is a transport-level
        // dispatch primitive.  When a client posts  POST /mcp {command:"batch"}
        // (e.g. bim-orchestrator strips the revit_ prefix from revit_batch),
        // we parse the steps from params and delegate to the batch handler so
        // that both POST /mcp (with command:"batch") and POST /mcp/batch are
        // equivalent.  This closes the stdio ↔ HTTP parity gap.
        if (string.Equals(commandName, "batch", StringComparison.OrdinalIgnoreCase))
        {
            await HandleSingleAsBatchAsync(request, response, parameters, dryRun, meta).ConfigureAwait(false);
            return;
        }

        JsonObject result;
        try
        {
            result = await _handler.EnqueueAsync(commandName, parameters, dryRun, meta).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = JsonResult.Error("dispatch_failed", ex.Message, ex.GetType().FullName);
        }

        if (!dryRun && RetainResult(commandName)) _operations.Finish(meta.RequestId!, result);
        await WriteJsonAsync(response, StatusForResult(result), result).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles POST /mcp {command:"batch", params:{steps:[...], stopOnError?:bool}}
    /// by parsing the steps from params and routing to <see cref="HandleBatchAsync"/>.
    /// Keeps stdio ↔ HTTP-direct parity: the orchestrator strips the revit_ prefix
    /// and always posts to /mcp, never to /mcp/batch.
    /// </summary>
    private async Task HandleSingleAsBatchAsync(
        HttpListenerRequest request,
        HttpListenerResponse response,
        JsonObject? parameters,
        bool dryRun,
        RequestMeta meta)
    {
        var (steps, stopOnError, error) = ParseBatchParams(parameters);
        if (error is not null)
        {
            await WriteJsonAsync(response, 400,
                JsonResult.Error("bad_request", error))
                .ConfigureAwait(false);
            return;
        }

        JsonObject result;
        try
        {
            result = await _handler.EnqueueBatchAsync(steps!, stopOnError, dryRun, meta).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = JsonResult.Error("dispatch_failed", ex.Message, ex.GetType().FullName);
        }

        if (!dryRun && steps!.Any(step => RetainResult(step.CommandName)))
            _operations.Finish(meta.RequestId!, result);
        await WriteJsonAsync(response, StatusForResult(result), result).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses the steps array and stopOnError flag from the <c>params</c> object of a
    /// POST /mcp {command:"batch"} request.  Exposed as <c>internal</c> for unit testing
    /// without spinning up an HttpListener.
    /// Returns (steps, stopOnError, null) on success, or (null, _, errorMessage) on failure.
    /// </summary>
    internal static (List<BatchStep>? Steps, bool StopOnError, string? Error)
        ParseBatchParams(JsonObject? parameters)
    {
        if (parameters?["steps"] is not JsonArray stepsArray)
            return (null, true, "Batch command requires params.steps array.");

        if (stepsArray.Count > MaxBatchSteps)
            return (null, true, $"Batch has {stepsArray.Count} steps; the maximum is {MaxBatchSteps}.");

        var stopOnError = parameters["stopOnError"]?.GetValue<bool>() ?? true;
        var steps = new List<BatchStep>(stepsArray.Count);

        foreach (var node in stepsArray)
        {
            if (node is not JsonObject step)
                return (null, stopOnError, "Each step must be an object.");

            var name = step["command"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
                return (null, stopOnError, "Each step must have a 'command' field.");

            var paramsObj = step["params"] as JsonObject;
            var detachedParams = paramsObj is null
                ? new JsonObject()
                : JsonNode.Parse(paramsObj.ToJsonString())!.AsObject();

            steps.Add(new BatchStep(name!, detachedParams));
        }

        return (steps, stopOnError, null);
    }

    private async Task HandleBatchAsync(HttpListenerRequest request, HttpListenerResponse response,
        RequestMeta meta)
    {
        var envelope = await ReadJsonObjectAsync(request, response).ConfigureAwait(false);
        if (envelope is null) return;

        if (envelope["steps"] is not JsonArray stepsArray)
        {
            await WriteJsonAsync(response, 400,
                JsonResult.Error("bad_request",
                    "Body must contain a 'steps' array."))
                .ConfigureAwait(false);
            return;
        }

        if (stepsArray.Count > MaxBatchSteps)
        {
            await WriteJsonAsync(response, 400,
                JsonResult.Error("too_many_steps",
                    $"Batch has {stepsArray.Count} steps; the maximum is {MaxBatchSteps}."))
                .ConfigureAwait(false);
            return;
        }

        var stopOnError = envelope["stopOnError"]?.GetValue<bool>() ?? true;
        var dryRun = ParseDryRun(request, envelope);
        meta = WithApproval(meta, envelope);

        var steps = new List<BatchStep>(stepsArray.Count);
        foreach (var node in stepsArray)
        {
            if (node is not JsonObject step)
            {
                await WriteJsonAsync(response, 400,
                    JsonResult.Error("bad_request", "Each step must be an object."))
                    .ConfigureAwait(false);
                return;
            }

            var name = step["command"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name))
            {
                await WriteJsonAsync(response, 400,
                    JsonResult.Error("bad_request", "Each step must have a 'command' field."))
                    .ConfigureAwait(false);
                return;
            }

            // Detach the params object from its parent so the dispatcher can re-parent it.
            var paramsObj = (step["params"] as JsonObject);
            JsonObject detachedParams;
            if (paramsObj is null)
            {
                detachedParams = new JsonObject();
            }
            else
            {
                detachedParams = JsonNode.Parse(paramsObj.ToJsonString())!.AsObject();
            }
            steps.Add(new BatchStep(name!, detachedParams));
        }

        JsonObject result;
        try
        {
            result = await _handler.EnqueueBatchAsync(steps, stopOnError, dryRun, meta).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = JsonResult.Error("dispatch_failed", ex.Message, ex.GetType().FullName);
        }

        if (!dryRun && steps!.Any(step => RetainResult(step.CommandName)))
            _operations.Finish(meta.RequestId!, result);
        await WriteJsonAsync(response, StatusForResult(result), result).ConfigureAwait(false);
    }

    private static async Task<JsonObject?> ReadJsonObjectAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        // Reject oversized bodies up-front when the client declares Content-Length.
        if (request.ContentLength64 > MaxRequestBytes)
        {
            await WriteJsonAsync(response, 413,
                JsonResult.Error("payload_too_large",
                    $"Request body {request.ContentLength64} bytes exceeds the {MaxRequestBytes}-byte limit."))
                .ConfigureAwait(false);
            return null;
        }

        // JSON is canonically UTF-8 (RFC 8259). HttpListenerRequest.ContentEncoding
        // falls back to Encoding.Default when Content-Type omits charset, which has
        // bitten us with mojibake (em-dash, §) on requests where the client sent
        // valid UTF-8 bytes. Force UTF-8 on the read path.
        string body;
        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            body = await reader.ReadToEndAsync().ConfigureAwait(false);

        // Backstop for chunked requests (Content-Length unknown / -1).
        if (Encoding.UTF8.GetByteCount(body) > MaxRequestBytes)
        {
            await WriteJsonAsync(response, 413,
                JsonResult.Error("payload_too_large",
                    $"Request body exceeds the {MaxRequestBytes}-byte limit."))
                .ConfigureAwait(false);
            return null;
        }

        try
        {
            if (JsonNode.Parse(body) is JsonObject obj) return obj;
            await WriteJsonAsync(response, 400,
                JsonResult.Error("bad_request", "Body must be a JSON object.")).ConfigureAwait(false);
            return null;
        }
        catch (JsonException ex)
        {
            await WriteJsonAsync(response, 400,
                JsonResult.Error("bad_json", ex.Message)).ConfigureAwait(false);
            return null;
        }
    }

    internal static Task WriteOperationLookupAsync(HttpListenerResponse response, string path, OperationHistory history)
    {
        var id = Uri.UnescapeDataString(path["/operations/".Length..]);
        var (status, body) = history.Lookup(id);
        return WriteJsonAsync(response, status, body);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, JsonObject body)
    {
        // Errors refused before dispatch have no transaction to roll back.
        if (body["error"] is JsonObject error && !body.ContainsKey("outcome"))
            body["outcome"] = error["code"]?.GetValue<string>() is "internal" or "dispatch_failed" or "duplicate_request"
                ? "unknown" : "not_run";
        response.StatusCode = statusCode;
        response.ContentEncoding = Encoding.UTF8;
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
    }
}
