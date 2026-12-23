# Shared by the bundle installer and uninstaller. Never truncate a live config in place.
function Save-ClientConfig([string]$Path, [string]$Text) {
    $folder = Split-Path -Parent $Path
    [IO.Directory]::CreateDirectory($folder) | Out-Null
    $temp = Join-Path $folder ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllText($temp, $Text, [Text.UTF8Encoding]::new($false))
        if ([IO.File]::Exists($Path)) {
            [IO.File]::Replace($temp, $Path, "$Path.bak-$(Get-Date -Format yyyyMMdd-HHmmss-fffffff)")
        } else {
            [IO.File]::Move($temp, $Path)
        }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

function Update-JsonServers([string]$Path, $Entries, [switch]$Replace, [switch]$Remove) {
    $config = [pscustomobject]@{}
    if ([IO.File]::Exists($Path)) {
        $raw = [IO.File]::ReadAllText($Path)
        if ($raw.Trim()) {
            if (!$raw.TrimStart().StartsWith('{')) { throw "Expected a JSON object." }
            $config = ConvertFrom-Json -InputObject $raw -ErrorAction Stop
        }
    }
    if ($null -eq $config.mcpServers) {
        $config | Add-Member -MemberType NoteProperty -Name mcpServers -Value ([pscustomobject]@{}) -Force
    }
    $servers = $config.mcpServers
    if ($servers -isnot [pscustomobject]) { throw "Expected an mcpServers object." }
    $changed = @()
    foreach ($name in $Entries.Keys) {
        $exists = $null -ne $servers.PSObject.Properties[$name]
        if ($Remove) {
            if (!$exists) { continue }
            $servers.PSObject.Properties.Remove($name)
        } else {
            if ($exists -and !$Replace) { continue }
            $servers | Add-Member -MemberType NoteProperty -Name $name -Value $Entries[$name] -Force
        }
        $changed += $name
    }
    if ($changed.Count) {
        # Keep nested arrays as arrays, even if they only contain one item.
        $json = ConvertTo-Json -InputObject $config -Depth 100 -WarningAction Stop
        Save-ClientConfig $Path ($json + [Environment]::NewLine)
    }
    return $changed
}

function Format-TomlSnippet($Entries) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($name in $Entries.Keys) {
        $e = $Entries[$name]
        $argsToml = (($e.args | ForEach-Object { ConvertTo-Json -InputObject $_ -Compress }) -join ', ')
        $envToml = (($e.env.GetEnumerator() | ForEach-Object { '{0} = "{1}"' -f $_.Key, $_.Value }) -join ', ')
        [void]$sb.AppendLine("[mcp_servers.$name]")
        [void]$sb.AppendLine('command = "node"')
        [void]$sb.AppendLine("args = [$argsToml]")
        [void]$sb.AppendLine("tool_timeout_sec = 960")
        [void]$sb.AppendLine("env = { $envToml }")
        [void]$sb.AppendLine()
    }
    return $sb.ToString()
}

function Update-TomlServers([string]$Path, $Entries, [switch]$Replace, [switch]$Remove) {
    $raw = ''
    if ([IO.File]::Exists($Path)) { $raw = [IO.File]::ReadAllText($Path) }
    # Only edit table-form server entries. Avoid treating table-like text inside
    # multi-line strings as real headers, or duplicating an inline/dotted server.
    if ($raw.Contains('"""') -or $raw.Contains("'''") -or
        $raw -cmatch '(?m)^[ \t]*["'']?(?:mcp_servers|revit-\d{4})["'']?[ \t]*[.=]') {
        throw "Unsupported TOML layout. Configure the server manually."
    }

    $kept = [Text.StringBuilder]::new()
    $seen = @{}
    $skip = $false
    $key = '(?:[A-Za-z0-9_-]+|"(?:\\.|[^"\\])*"|''[^'']*'')'
    $header = '^\s*\[{1,2}\s*(?<key>' + $key + '(?:\s*\.\s*' + $key + ')*)\s*\]{1,2}\s*(?:#.*)?$'
    foreach ($line in [regex]::Split($raw, '(?<=\n)')) {
        if ($line -cmatch $header) {
            $table = $Matches.key
            $skip = $false
            if ($table -cmatch '^["'']?mcp_servers["'']?\s*\.\s*["'']?(revit-\d{4})["'']?(?:\s*\.|$)') {
                $name = $Matches[1]
                $seen[$name] = $true
                $skip = ($Replace -or $Remove) -and $Entries.Contains($name)
            }
        }
        if (!$skip) { [void]$kept.Append($line) }
    }
    $changed = @()
    $add = [ordered]@{}
    foreach ($name in $Entries.Keys) {
        if ($Remove) {
            if (!$seen[$name]) { continue }
        } else {
            if ($seen[$name] -and !$Replace) { continue }
            $add[$name] = $Entries[$name]
        }
        $changed += $name
    }
    if ($changed.Count) {
        if ($add.Count) {
            if ($kept.Length) { [void]$kept.AppendLine() }
            [void]$kept.Append((Format-TomlSnippet $add))
        }
        Save-ClientConfig $Path $kept.ToString()
    }
    return $changed
}
