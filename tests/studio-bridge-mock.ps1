# A local stand-in for the Service Studio MCP Bridge (o11-mcp 0.18.0), for tests/studio-bridge-check.ps1. The tool names,
# arguments and result shapes follow the bridge's tools/list and answers on a real Service Studio (2026-11-29):
# {"Environment": {...}, "Result": {"Total", "Returned", "Note", "Items"}}, getModuleVersions with its list under Versions,
# getApplicationDependencies with Result a list, downloadModule with Path, Bytes, Sha256, Version, IsPublishedVersion.
# Three bridges on three ports: $Port full, $Port+1 without getApplicationDependencies (as an older bridge), $Port+2 a
# Service Studio not signed in. Every request needs "Authorization: Bearer $Token" (else 401). The environment is read
# from $StateFile on every request (the check edits it): modules {Name, Key, App, Version, Published, Fixture, and optionally AppKey and AppFlag}; a module's
# file is $OmlDir/<Fixture> when it has one, else a short text. Each download is a line "<Name> <version>" in $DownloadLog.
# listModules answers as server-sent events (as an MCP server may); a write tool, or a request of the wrong shape, is
# written to $ProblemFile, so the check fails with the reason.
param([int]$Port, [string]$Token, [string]$ReadyFile, [string]$ProblemFile, [string]$StateFile, [string]$OmlDir, [string]$DownloadLog)
$ErrorActionPreference = 'Stop'
$listener = [System.Net.HttpListener]::new()
foreach ($p in 0..2) { $listener.Prefixes.Add("http://127.0.0.1:$($Port + $p)/") }
$listener.Start()
$readTools = @('status', 'listApplications', 'listModules', 'getModuleVersions', 'getConsumers', 'getElementConsumers', 'searchPublicElements', 'getApplicationDependencies', 'listReferenceable', 'downloadModule')
$writeTools = @('openModule', 'closeModule', 'closeDialog', 'addDependency', 'uploadModules', 'createApplication', 'updateApplication', 'createModule', 'cloneModule', 'moveModule', 'convertModule', 'setReferenceTenantIdentifier', 'layoutFlows')
$envInfo = [ordered]@{ Host = 'mock-env.example.com'; DisplayName = 'mock-env.example.com'; User = 'dev@example.com' }

function Page($items, $limit) {
    $all = @($items); $n = if ($limit) { [int]$limit } else { 200 }
    $some = @($all | Select-Object -First $n)
    [ordered]@{ Total = $all.Count; Returned = $some.Count; Note = $(if ($all.Count -gt $some.Count) { "The first $($some.Count) of $($all.Count)." } else { $null }); Items = $some }
}
function Wrap($result) { [ordered]@{ Environment = $envInfo; Result = $result } }
# An application's key: AppKey on its modules when the state gives one (a real OutSystems key), else app-<name>.
function AppKey($module) { if ($module.AppKey) { $module.AppKey } else { "app-$($module.App)" } }
function Fail-Tool($text) { throw [System.ArgumentException]::new($text) }

function Invoke-Tool($name, $a, $mode, $state) {
    $mods = @($state.modules)
    switch ($name) {
        'status' {
            $conn = [Collections.ArrayList]::new()
            if ($mode -ne 2) { [void]$conn.Add([ordered]@{ Module = $null; Host = $envInfo.Host; DisplayName = $envInfo.DisplayName; User = $envInfo.User; Ready = $true }) }
            return [ordered]@{ Bridge = '0.18.0-mock'; ServiceStudio = '11.55.98.65437'; Port = $Port; Connections = $conn; Capabilities = @{}; Tabs = [Collections.ArrayList]::new(); Extra = 'ignored' }
        }
        'listApplications' {
            $apps = @($mods | ForEach-Object { $_.App } | Where-Object { $_ } | Sort-Object -Unique)
            if ($a.filter) { $apps = @($apps | Where-Object { $_ -like "*$($a.filter)*" }) }
            $items = @($apps | ForEach-Object { $app = $_; $first = @($mods | Where-Object App -eq $app)[0]
                $row = [ordered]@{ Name = $app; ApplicationKind = 'CrossDevice'; Key = (AppKey $first); Modules = @($mods | Where-Object App -eq $app | ForEach-Object Name | Sort-Object) }
                if ($first.AppFlag) { $row[$first.AppFlag] = $true }   # a flag Studio may expose (IsSystem, ...): read by oml when present
                $row })
            return Wrap (Page $items $a.limit)
        }
        'listModules' {
            $list = @($mods | Sort-Object Name)
            if ($a.application) { $list = @($list | Where-Object { $_.App -eq $a.application }) }
            if ($a.filter) { $list = @($list | Where-Object { $_.Name -like "*$($a.filter)*" }) }
            $items = @($list | ForEach-Object {
                $row = [ordered]@{ Name = $_.Name; Kind = 'Espace'; ESpaceKind = 'CrossDevice'; ApplicationName = $(if ($_.App) { $_.App } else { $null }); Version = $_.Version; IsActive = $true
                                   UploadDate = '2026-11-08T23:34:56.0230000+04:00'; UploaderUsername = 'dev@example.com'; NewField = 1 }
                if ($a.details) { $row.Description = ''; $row.Key = $_.Key; $row.ApplicationKey = (AppKey $_) }
                $row })
            return Wrap (Page $items $a.limit)
        }
        'getModuleVersions' {
            $m = $mods | Where-Object Name -eq $a.module
            if (-not $m) { Fail-Tool "No module named $($a.module)." }
            $items = @($m.Version..1 | ForEach-Object { [ordered]@{ Version = $_; UploadDate = "2026-11-0$([math]::Min($_, 9))T10:00:00Z"; UploaderUsername = 'dev@example.com'; UploaderName = 'Dev'; CommitMessage = "v$_"; Published = ($_ -eq $m.Published) } })
            return Wrap ([ordered]@{ Module = $m.Name; PublishedVersion = $m.Published; Versions = (Page $items $a.limit) })
        }
        'getConsumers' {
            if (-not ($mods | Where-Object Name -eq $a.module)) { Fail-Tool "No module named $($a.module)." }
            $items = @($mods | Where-Object Name -ne $a.module | Sort-Object Name | ForEach-Object { [ordered]@{ Name = $_.Name; Key = $_.Key; Application = $_.App } })
            return Wrap (Page $items $a.limit)
        }
        'getElementConsumers' {
            if ($a.element -ne 'GetOrders') { Fail-Tool "No module exposes a public element named $($a.element)." }
            if ($a.producer -and $a.producer -ne 'Reg') { Fail-Tool "No module exposes a public element named $($a.element) in $($a.producer)." }
            return Wrap (Page @([ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; Application = 'Shop: Main*.' }) $a.limit)
        }
        'searchPublicElements' {
            $all = @(
                [ordered]@{ Name = 'GetOrders'; Kind = 'Action'; Producer = 'Reg'; Description = 'Lists orders.'; Key = 'e1' },
                [ordered]@{ Name = 'Order'; Kind = 'Entity'; Producer = 'Reg'; Description = ''; Key = 'e2' },
                [ordered]@{ Name = 'GetShop'; Kind = 'Action'; Producer = 'RegSvc'; Description = ''; Key = 'e3' })
            $hits = @($all | Where-Object { (-not $a.text -or $_.Name -like "*$($a.text)*") -and (-not $a.producer -or $_.Producer -eq $a.producer) -and (-not $a.kind -or $_.Kind -eq $a.kind) })
            return Wrap (Page $hits $a.limit)
        }
        'getApplicationDependencies' {
            if ($mode -eq 1) { throw [System.MissingMethodException]::new() }
            if (-not ($mods | Where-Object App -eq $a.application)) { Fail-Tool "No application named $($a.application)." }
            return Wrap @([ordered]@{ Name = 'OutSystems UI'; Description = ''; ApplicationKind = 'CrossDevice'; IsIsolated = $false; Key = 'app-oui' })
        }
        'downloadModule' {
            $m = $mods | Where-Object Name -eq $a.module
            if (-not $m) { Fail-Tool "No module named $($a.module)." }
            $v = if (-not $a.version -or $a.version -eq 'published') { if ($m.Published) { $m.Published } else { $m.Version } } elseif ($a.version -eq 'latest') { $m.Version } else { [int]$a.version }
            if ($v -lt 1 -or $v -gt $m.Version) { Fail-Tool "Module $($m.Name) has no version $v." }
            if (-not $a.outputDir -or -not [IO.Path]::IsPathRooted($a.outputDir)) { throw "downloadModule without an absolute outputDir: $($a.outputDir)" }
            $path = Join-Path $a.outputDir "$($m.Name).v$v.oml"
            if ($m.Fixture) { Copy-Item -LiteralPath (Join-Path $OmlDir $m.Fixture) $path -Force } else { [IO.File]::WriteAllText($path, "mock module $($m.Name) version $v") }
            Add-Content -LiteralPath $DownloadLog -Value "$($m.Name) $v"
            $sha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            return Wrap ([ordered]@{ Module = $m.Name; Path = $path.Replace('\', '/'); Bytes = (Get-Item -LiteralPath $path).Length; Sha256 = $sha; Version = $v; VersionId = 100 + $v
                                     IsPublishedVersion = ($v -eq $m.Published); UploadedBy = 'dev@example.com'; UploadDate = '2026-11-08T23:34:56Z'; Comment = '' })
        }
    }
    throw [System.MissingMethodException]::new()
}

Set-Content -LiteralPath $ReadyFile -Value 'ready'
try {
    while ($listener.IsListening) {
        $pending = $listener.GetContextAsync()
        while (!$pending.IsCompleted) { Start-Sleep -Milliseconds 10 }
        $context = $pending.GetAwaiter().GetResult(); $request = $context.Request; $response = $context.Response
        $mode = $request.Url.Port - $Port
        $code = 200; $body = $null; $sse = $false
        try {
            if ($request.HttpMethod -ne 'POST' -or $request.Url.AbsolutePath -ne '/mcp') { $code = 404 }
            elseif ($request.Headers['Authorization'] -cne "Bearer $Token") { $code = 401 }
            else {
                if ($request.Headers['Accept'] -notmatch 'application/json' -or $request.Headers['Accept'] -notmatch 'text/event-stream') { throw "Accept header: $($request.Headers['Accept'])" }
                $reader = [IO.StreamReader]::new($request.InputStream); $text = $reader.ReadToEnd(); $reader.Dispose()
                $msg = $text | ConvertFrom-Json -AsHashtable
                if ($msg.jsonrpc -ne '2.0') { throw "not JSON-RPC 2.0: $text" }
                if (-not $msg.ContainsKey('id')) { $code = 202 }   # a notification
                elseif ($msg.method -eq 'initialize') {
                    $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ protocolVersion = '2025-06-18'; capabilities = @{ tools = @{ listChanged = $false } }; serverInfo = @{ name = 'servicestudio-bridge'; version = '0.18.0-mock' } } }
                }
                elseif ($msg.method -eq 'tools/list') {
                    $names = @($readTools + $writeTools | Where-Object { -not ($mode -eq 1 -and $_ -eq 'getApplicationDependencies') })
                    $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ tools = @($names | ForEach-Object { @{ name = $_; description = ''; inputSchema = @{ type = 'object' } } }) } }
                }
                elseif ($msg.method -eq 'tools/call') {
                    $name = $msg.params.name
                    if ($writeTools -contains $name) { Add-Content -LiteralPath $ProblemFile -Value "write tool called: $name"; throw "write tool $name" }
                    $state = Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json
                    try {
                        if ($mode -eq 1 -and $name -eq 'getApplicationDependencies') { throw [System.MissingMethodException]::new() }
                        $result = Invoke-Tool $name $msg.params.arguments $mode $state
                        $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ content = @(@{ type = 'text'; text = ($result | ConvertTo-Json -Depth 20 -Compress) }); isError = $false } }
                        $sse = $name -eq 'listModules'
                    } catch [System.ArgumentException] {
                        $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ content = @(@{ type = 'text'; text = $_.Exception.Message }); isError = $true } }
                    } catch [System.MissingMethodException] {
                        $body = @{ jsonrpc = '2.0'; id = $msg.id; error = @{ code = -32602; message = "Unknown tool: $name" } }
                    }
                }
                else { $body = @{ jsonrpc = '2.0'; id = $msg.id; error = @{ code = -32601; message = "Method not found: $($msg.method)" } } }
            }
        } catch {
            Add-Content -LiteralPath $ProblemFile -Value "$($request.HttpMethod) $($request.Url): $_"
            $code = 418
        }
        $response.StatusCode = $code
        if ($body) {
            $json = $body | ConvertTo-Json -Depth 30 -Compress
            if ($sse) { $response.ContentType = 'text/event-stream'; $json = "event: message`ndata: $json`n`n" } else { $response.ContentType = 'application/json' }
            $bytes = [Text.Encoding]::UTF8.GetBytes($json)
            $response.OutputStream.Write($bytes, 0, $bytes.Length)
        }
        $response.Close()
    }
} finally { $listener.Stop() }
