using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using Autodesk.Revit.UI;
using RevitMCPAddin.Commands;
using RevitMCPAddin.Packs;
using RevitMCPAddin.Panel;
using RevitMCPAddin.Server;

namespace RevitMCPAddin;

/// <summary>
/// Entry point for the Revit MCP Addin.  Loaded by Revit at startup via the
/// .addin manifest.  Starts an in-process HTTP server that the external MCP
/// server (TypeScript / stdio) talks to, and wires up an ExternalEvent so all
/// Revit API work runs on the main UI thread.
///
/// Auth: on startup a random 32-byte token is generated and, once the listener has bound its
/// port, written to <c>%APPDATA%\Autodesk\Revit\Addins\{version}\revit-mcp-token.txt</c>.
/// The TypeScript MCP server reads that file to authenticate HTTP requests.
/// Token auth is unconditional — there is no switch to disable it (the old
/// REVIT_MCP_AUTH=false escape hatch was removed in 0.8.17).
/// </summary>
public sealed class App : IExternalApplication
{
    // Default base port.  When multiple Revit versions run side-by-side each
    // needs its own port.  The addin auto-assigns:
    //   Revit 2026 → 7891,  2027 → 7892,  2028 → 7893, …
    // Override with env var REVIT_MCP_PORT before launching Revit.
    private const int DefaultBasePort = 7891;
    private const int BaseRevitYear = 2026;

    private RevitMCPExternalEventHandler? _handler;
    private ExternalEvent? _externalEvent;
    private McpHttpServer? _httpServer;
    private AuditLog? _audit;
    private DialogMonitor? _dialogs;
    private AutoAuditPanelView? _panelView;
    private AutoAuditPanelView? _extraPanelView;

    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            var revitVersion = application.ControlledApplication.VersionNumber;

            var registry = new CommandRegistry();
            registry.RegisterDefaults();

            // Opt-in command packs (revit-mcp-packs.json). Registered before the listener starts so
            // /commands and /health never show a half-loaded set; a bad pack is reported, never fatal.
            try
            {
                PackLoader.LoadAll(revitVersion, registry, LogToConsole);
            }
            catch (Exception ex)
            {
                LogToConsole($"[RevitMCP] Packs unavailable: {ex.Message}");
            }

            _handler = new RevitMCPExternalEventHandler(registry);

            // Write gates: per-command audit JSONL + read-back policy (revit-mcp-audit.json,
            // defaults when absent). A bad setting falls back to its default; audit write
            // failures never affect commands (fail-open, reported on /health).
            var auditSettings = AuditConfig.Load(revitVersion);
            foreach (var err in auditSettings.Errors) LogToConsole($"[RevitMCP] Audit config: {err}");
            _audit = new AuditLog(auditSettings, LogToConsole);
            _handler.ConfigureWriteGates(_audit.Enabled ? _audit : null,
                new WriteGateOptions
                {
                    VerifyFailure = auditSettings.VerifyFailure,
                    Mutation = auditSettings.MutationMode,
                    ConfirmDeletes = auditSettings.ConfirmDeletes,
                    ReadOnly = auditSettings.ReadOnly,
                });
            LogToConsole(_audit.Enabled
                ? $"[RevitMCP] Audit ON → {auditSettings.Directory} (params: {auditSettings.LogParams}, " +
                  $"reads: {auditSettings.IncludeReads}, verifyFailure: {auditSettings.VerifyFailure})"
                : "[RevitMCP] Audit OFF (revit-mcp-audit.json)");
            if (auditSettings.MutationMode == MutationMode.PreviewRequired)
                LogToConsole("[RevitMCP] mutationMode: preview_required — model writes need the approvalToken " +
                             "from a dry-run of the same request");
            if (auditSettings.ConfirmDeletes)
                LogToConsole("[RevitMCP] deleteSideEffects: confirm — deleting unnamed 3D elements needs a confirmToken");
            // Dialog policy (revit-mcp-dialog-policy.json, opt-in). Subscribed here, not per command:
            // a dialog raised while Revit opens a model from the command line or the UI fires when
            // no ExternalEvent can run. No file = no subscription, so Revit's dialogs behave
            // exactly as they do without the policy.
            var dialogSettings = DialogPolicyConfig.Load(revitVersion);
            foreach (var err in dialogSettings.Errors) LogToConsole($"[RevitMCP] Dialog policy: {err}");
            if (dialogSettings.Enabled)
            {
                _dialogs = new DialogMonitor(dialogSettings, LogToConsole);
                application.DialogBoxShowing += _dialogs.OnDialogBoxShowing;
                _handler.ConfigureDialogs(_dialogs);
                LogToConsole($"[RevitMCP] Dialog policy ON — {dialogSettings.Rules.Count} rule(s)" +
                             (dialogSettings.Log ? $", log → {dialogSettings.Directory}" : ", no log file"));
            }

            _externalEvent = ExternalEvent.Create(_handler);
            _handler.AttachExternalEvent(_externalEvent);
            application.ViewActivated += OnViewActivated;

            var port = ResolvePort(revitVersion);
            var authToken = GenerateAuthToken();

            _httpServer = new McpHttpServer(port, _handler, authToken, _audit, _dialogs);
            _httpServer.Start();
            // Persist only once the port is ours. A secondary Revit.exe process fails the
            // bind (HttpListenerException 183) and used to overwrite the token file with a
            // value nobody listens with, so every MCP call then failed with 401.
            PersistAuthToken(revitVersion, authToken);

            // Log the actual build so the Revit journal / DebugView shows which dll
            // was loaded — the fastest way to spot a stale dll shadowing a newer one
            // without hitting /health.
            LogToConsole(
                $"[RevitMCP] Build {BuildInfo.Version} " +
                $"({BuildInfo.GitBranch}@{BuildInfo.GitCommit}, {BuildInfo.GitState}, " +
                $"{BuildInfo.BuildTimestampUtc}) — {registry.Count} commands" +
                (registry.PackCommandCount > 0 ? $" ({registry.PackCommandCount} from packs)" : "") + ", " +
                $"capability {BuildInfo.CapabilityHash(registry.Names)}");

            LogToConsole($"[RevitMCP] Listening on http://127.0.0.1:{port}/ (auth=ON)");

            // AutoAudit dockable panel (P3-4). Just a browser onto the AutoAudit
            // UI URL — a failure here must NEVER take down the MCP server above,
            // so it gets its own try/catch.
            try
            {
                RegisterAutoAuditPanel(application, revitVersion);
            }
            catch (Exception ex)
            {
                LogToConsole($"[RevitMCP] AutoAudit panel unavailable: {ex.Message}");
            }

            // Optional second pane — same browser-only pattern, independent of AutoAudit (its
            // own try/catch: a failure of either pane must never take the MCP server, or the
            // other pane, down). Opt-in: registers only when revit-mcp-extra-panel.json names
            // a URL, so a default install shows exactly one extra tab (AutoAudit).
            try
            {
                RegisterExtraPanel(application, revitVersion);
            }
            catch (Exception ex)
            {
                LogToConsole($"[RevitMCP] Extra panel unavailable: {ex.Message}");
            }

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            TaskDialog.Show("Revit MCP Addin",
                "Failed to start MCP HTTP server:\n\n" + ex);
            return Result.Failed;
        }
    }

    private void RegisterAutoAuditPanel(
        UIControlledApplication application, string revitVersion)
    {
        // Belt-and-braces: make sure our loose dependencies (the WebView2
        // managed assemblies deployed next to this dll) resolve from the
        // addin folder even if Revit's addin load-context probing misses
        // them. First live run failed exactly there (silent TypeLoad at the
        // call site).
        var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(
            Assembly.GetExecutingAssembly());
        var addinDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        if (alc is not null)
        {
            alc.Resolving += (ctx, name) =>
            {
                var candidate = Path.Combine(addinDir, name.Name + ".dll");
                return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
            };
        }

        _panelView = new AutoAuditPanelView(revitVersion);
        application.RegisterDockablePane(
            AutoAuditPaneProvider.PaneId, "AutoAudit",
            new AutoAuditPaneProvider(_panelView));

        // Revit's model-upgrade dialog can wedge WebView2's interop queue
        // (archi-lab.net/webview2-and-revits-dockable-panel) — dispose the
        // browser before a document transition, recreate after.
        application.ControlledApplication.DocumentClosing +=
            (_, _) => _panelView?.Suspend();
        application.ControlledApplication.DocumentOpened +=
            (_, _) => _panelView?.Resume();

        // DocumentClosing fires for ANY document, including a background one
        // closed while another stays open — and then no DocumentOpened follows,
        // so Resume() never runs and the pane stays paused for the rest of the
        // session (reproduce: open A, open B, close A). Revit activates a view
        // in the surviving document after such a close, so ViewActivated is the
        // missing way back. Cheap to fire repeatedly: Resume() collapses bursts
        // through the dispatcher and EnsureWebViewCore returns early once the
        // browser already exists.
        application.ViewActivated += (_, _) => _panelView?.Resume();

        var tab = "AutoAudit";
        application.CreateRibbonTab(tab);
        var ribbonPanel = application.CreateRibbonPanel(tab, "AutoAudit");
        var button = new PushButtonData(
            "AutoAuditShowPanel", "AutoAudit\nPanel",
            Assembly.GetExecutingAssembly().Location,
            typeof(ShowAutoAuditPanelCommand).FullName)
        {
            ToolTip = "Show the AutoAudit audit panel (WebView2). "
                + "If the embedded view is unavailable it opens in your browser.",
        };
        ribbonPanel.AddItem(button);
    }

    private void RegisterExtraPanel(
        UIControlledApplication application, string revitVersion)
    {
        var settings = ExtraPanelConfig.Resolve(revitVersion);
        if (settings is null)
        {
            LogToConsole("[RevitMCP] Extra panel: not configured " +
                         "(no usable revit-mcp-extra-panel.json) — skipped.");
            return;
        }

        // Same WebView2 assembly-resolution shim as AutoAudit — added independently so this pane
        // works even if AutoAudit registration bailed before installing its own (idempotent: the
        // first resolver to return non-null wins).
        var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(
            Assembly.GetExecutingAssembly());
        var addinDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        if (alc is not null)
        {
            alc.Resolving += (ctx, name) =>
            {
                var candidate = Path.Combine(addinDir, name.Name + ".dll");
                return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
            };
        }

        // Distinct URL (revit-mcp-extra-panel.json, no default) and a DISTINCT WebView2
        // user-data folder so the two panes' browser profiles don't lock each other.
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RevitMCPAddin", "WebView2", "Extra", revitVersion);
        _extraPanelView = new AutoAuditPanelView(settings.Url, userDataFolder, settings.Label);
        application.RegisterDockablePane(
            ExtraPaneProvider.PaneId, settings.Label,
            new ExtraPaneProvider(_extraPanelView));

        application.ControlledApplication.DocumentClosing +=
            (_, _) => _extraPanelView?.Suspend();
        application.ControlledApplication.DocumentOpened +=
            (_, _) => _extraPanelView?.Resume();

        // DocumentClosing fires for ANY document, including a background one
        // closed while another stays open — and then no DocumentOpened follows,
        // so Resume() never runs and the pane stays paused for the rest of the
        // session (reproduce: open A, open B, close A). Revit activates a view
        // in the surviving document after such a close, so ViewActivated is the
        // missing way back. Cheap to fire repeatedly: Resume() collapses bursts
        // through the dispatcher and EnsureWebViewCore returns early once the
        // browser already exists.
        application.ViewActivated += (_, _) => _extraPanelView?.Resume();

        // Own ribbon tab by default — decoupled from AutoAudit's tab (either registration may
        // fail independently, so neither may assume the other created a tab). The config may
        // name an existing tab (e.g. "AutoAudit") to share it; CreateRibbonTab throws for a
        // duplicate name and that is the one failure that is fine to swallow here.
        try
        {
            application.CreateRibbonTab(settings.Tab);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Tab already exists — share it.
        }
        var ribbonPanel = application.CreateRibbonPanel(settings.Tab, settings.Label);
        var button = new PushButtonData(
            "ExtraPanelShow", settings.Label + "\nPanel",
            Assembly.GetExecutingAssembly().Location,
            typeof(ShowExtraPanelCommand).FullName)
        {
            ToolTip = $"Show the {settings.Label} panel (WebView2) at {settings.Url}. "
                + "If the embedded view is unavailable it opens in your browser.",
        };
        ribbonPanel.AddItem(button);
    }

    private void OnViewActivated(object? sender, Autodesk.Revit.UI.Events.ViewActivatedEventArgs args)
    {
        if (sender is UIApplication ui) _handler?.RefreshDocument(ui);
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        application.ViewActivated -= OnViewActivated;
        try
        {
            _httpServer?.Stop();
        }
        catch
        {
            // best effort
        }
        if (_dialogs is not null)
        {
            try { application.DialogBoxShowing -= _dialogs.OnDialogBoxShowing; } catch { }
        }
        return Result.Succeeded;
    }

    private static int ResolvePort(string revitVersion)
    {
        // Explicit env var always wins.
        var raw = Environment.GetEnvironmentVariable("REVIT_MCP_PORT");
        if (int.TryParse(raw, out var p) && p > 0 && p < 65536)
            return p;

        // Auto-assign: 2026 → 7891, 2027 → 7892, 2028 → 7893, …
        if (int.TryParse(revitVersion, out var year) && year >= BaseRevitYear)
            return DefaultBasePort + (year - BaseRevitYear);

        return DefaultBasePort;
    }

    /// <summary>
    /// Generates a random 32-byte auth token (base64). It is written to disk separately, by
    /// <see cref="PersistAuthToken"/>, once the listener is up.
    /// Always returns a token — auth cannot be disabled (the REVIT_MCP_AUTH=false
    /// escape hatch was removed in 0.8.17: the listener is loopback-only, but an
    /// unauthenticated loopback port would still let any local process drive Revit).
    /// </summary>
    private static string GenerateAuthToken()
    {
        // Generate a cryptographically secure random token.
        var bytes = new byte[32];
        using (var rng = RandomNumberGenerator.Create())
            rng.GetBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// Writes the token where the MCP bridge reads it. Call only after the listener has started:
    /// a second Revit process of the same version fails to bind the port and must leave the file —
    /// which holds the token of the instance that owns the port — untouched.
    /// </summary>
    private static void PersistAuthToken(string revitVersion, string token)
    {
        // Write to a well-known location so the MCP server can read it.
        try
        {
            var addinsDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Autodesk", "Revit", "Addins", revitVersion);
            var tokenPath = Path.Combine(addinsDir, "revit-mcp-token.txt");
            File.WriteAllText(tokenPath, token);
            LogToConsole($"[RevitMCP] Auth token written to {tokenPath}");
        }
        catch (Exception ex)
        {
            LogToConsole($"[RevitMCP] Warning: could not write auth token file: {ex.Message}");
        }
    }

    private static void LogToConsole(string message)
    {
        try { System.Diagnostics.Debug.WriteLine(message); } catch { }
    }
}
