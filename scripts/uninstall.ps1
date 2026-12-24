<#
.SYNOPSIS
Remove RevitMCPServer - add-in, MCP server, and Claude config entries.

.DESCRIPTION
Mirrors install.ps1. With no arguments it removes the add-in from every Revit
version it finds it installed in, deletes the MCP server folder, and removes the
"revit-<ver>" entries from the Claude Desktop config (backing it up first).
Diagnostic logs are left in place and their location is reported.

.PARAMETER RevitVersions
Explicit list. Default: all supported years. A partial uninstall keeps the shared server.

.PARAMETER Client
Which client config(s) to clean. One or more of: claude, gemini, cursor, codex.
Default: all four. Only the "revit-<ver>" entries are removed from each.

.PARAMETER KeepClientConfig
Do not touch any client config. (-KeepClaudeConfig is kept as an alias.)

.PARAMETER ServerInstallDir
Where the MCP server was installed. Default: %LOCALAPPDATA%\RevitMCPServer
#>
param(
    [int[]]$RevitVersions,
    [ValidateSet("claude", "gemini", "cursor", "codex")]
    [string[]]$Client = @("claude", "gemini", "cursor", "codex"),
    [Alias("KeepClaudeConfig")]
    [switch]$KeepClientConfig,
    [string]$ServerInstallDir = "$env:LOCALAPPDATA\RevitMCPServer"
)

$ErrorActionPreference = "Stop"
. "$PSScriptRoot/client-config.ps1"
$SUPPORTED = @(2025, 2026, 2027)
function Info($m) { Write-Host $m -ForegroundColor Cyan }
function Good($m) { Write-Host "  OK  $m" -ForegroundColor Green }
function Warn($m) { Write-Host "  !!  $m" -ForegroundColor Yellow }

$versions = if ($RevitVersions) { $RevitVersions } else { $SUPPORTED }

# -- 1. Remove the add-in ------------------------------------------------------
Info "[1/3] Removing the Revit add-in"
$removedAny = $false
foreach ($ver in $versions) {
    $dir = "$env:APPDATA\Autodesk\Revit\Addins\$ver"
    $targets = @(
        "RevitMCPAddin.dll", "RevitMCPAddin.pdb",
        "RevitMCP.Core.dll", "RevitMCP.Core.pdb",
        "RevitMCPAddin.addin", "revit-mcp-token.txt",
        "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.Wpf.dll",
        "WebView2Loader.dll"
    ) | ForEach-Object { Join-Path $dir $_ }
    # revit-mcp-panel.json is the USER's panel-URL config - deliberately kept.
    $n = 0
    foreach ($t in $targets) { if (Test-Path $t) { Remove-Item $t -Force; $n++ } }
    if ($n -gt 0) { Good "Revit ${ver}: removed $n file(s) from $dir"; $removedAny = $true }
}
if (-not $removedAny) { Warn "No installed add-in found." }
Write-Host ""

# -- 2. Remove the MCP server --------------------------------------------------
Info "[2/3] Removing the MCP server"
if (@($SUPPORTED | Where-Object { $_ -notin $versions }).Count) {
    Good "Keeping the shared server for other Revit versions."
}
elseif (Test-Path $ServerInstallDir) {
    Remove-Item $ServerInstallDir -Recurse -Force
    Good "Deleted $ServerInstallDir"
}
else { Warn "No server folder at $ServerInstallDir" }
Write-Host ""

# -- 3. Clean the MCP client config(s) -----------------------------------------
$CLIENT_TARGETS = @{
    claude = @{ label = "Claude Desktop"; path = "$env:APPDATA\Claude\claude_desktop_config.json"; format = "json" }
    gemini = @{ label = "Gemini CLI";     path = "$env:USERPROFILE\.gemini\settings.json";         format = "json" }
    cursor = @{ label = "Cursor";         path = "$env:USERPROFILE\.cursor\mcp.json";               format = "json" }
    codex  = @{ label = "OpenAI Codex";   path = "$env:USERPROFILE\.codex\config.toml";             format = "toml" }
}
Info "[3/3] Cleaning MCP client config(s): $($Client -join ', ')"
if ($KeepClientConfig) { Warn "Skipping (-KeepClientConfig)." }
else {
    foreach ($c in ($Client | Select-Object -Unique)) {
        $t = $CLIENT_TARGETS[$c]
        if (-not (Test-Path $t.path)) { continue }
        try {
            $entries = [ordered]@{}
            foreach ($ver in $versions) { $entries["revit-$ver"] = $null }
            $removed = if ($t.format -eq "toml") {
                Update-TomlServers $t.path $entries -Remove
            } else {
                Update-JsonServers $t.path $entries -Remove
            }
            if ($removed) { Good "$($t.label): removed $($removed -join ', ')" }
        }
        catch { Warn "$($t.label): config unchanged. $($_.Exception.Message)" }
    }
}
Write-Host ""

$logDir = Join-Path $env:LOCALAPPDATA "RevitMCP\logs"
if (Test-Path $logDir) {
    Write-Host "Diagnostic logs were left in place (metadata only):" -ForegroundColor Yellow
    Write-Host "  $logDir   (delete with: Remove-Item '$logDir' -Recurse -Force)"
}
Write-Host "Uninstall complete. Restart Revit for it to take effect." -ForegroundColor Cyan
