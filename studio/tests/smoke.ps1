# Offline smoke test of oml studio (oml's part inside Service Studio), no Service Studio needed: builds the add-on, the
# hook and a fake process named ServiceStudio (fake-host), loads the hook into it through DOTNET_STARTUP_HOOKS as
# `oml studio start` does, and checks the HTTP and MCP surface: auth, Origin and Host refusals, initialize, tools/list,
# argument checks, clean failures outside Service Studio, the token's ACL, the version (oml's). Processes that are not
# Service Studio, OML_STUDIO_DISABLE=1, and apps on .NET 8 load nothing. Touches nothing outside a temporary folder.
# Usage: pwsh -NoProfile -File studio/tests/smoke.ps1 [-Work <folder>]
param([string]$Work)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$own = -not $Work
if ($own) { $Work = Join-Path ([IO.Path]::GetTempPath()) ('oml-studio-smoke-' + [guid]::NewGuid().ToString('N').Substring(0, 8)) }
New-Item -ItemType Directory -Force $Work | Out-Null
$failures = 0
$procs = [Collections.ArrayList]::new()
function Check([string]$Name, $Expected, $Actual) {
    if ("$Expected" -eq "$Actual") { Write-Host "ok   $Name" } else { Write-Host "FAIL ${Name}: expected [$Expected], got [$Actual]"; $script:failures++ }
}
function Build([string]$Project, [string]$Out, [string[]]$More = @()) {
    $log = & dotnet build $Project -c Release --nologo -v q -o $Out @More 2>&1
    if ($LASTEXITCODE -ne 0) { throw "build of $Project failed: $($log -join "`n")" }
}
$hook = Join-Path $Work 'hook'
$studioRoot = Join-Path $Work 'home'   # the child's LOCALAPPDATA: the add-on's home is <root>\oml-cli\studio
$studioHome = Join-Path $studioRoot 'oml-cli\studio'
$http = [Net.Http.HttpClient]::new(); $http.Timeout = [TimeSpan]::FromSeconds(15)
try {
    Build (Join-Path $repo 'src/ServiceStudioBridge.csproj') $hook
    Build (Join-Path $repo 'src/Hook/ServiceStudioBridge.Hook.csproj') $hook
    Build (Join-Path $repo 'tests/fake-host/FakeHost.csproj') (Join-Path $Work 'host') @('-f', 'net10.0')
    # The free port is picked after the builds: picked before them, another unit running in parallel could take it meanwhile.
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $probe.Start(); $port = $probe.LocalEndpoint.Port; $probe.Stop()
    New-Item -ItemType Directory -Force $studioHome | Out-Null
    Set-Content -LiteralPath (Join-Path $studioHome 'config.json') -Value "{ `"port`": $port }"
    $url = "http://127.0.0.1:$port/mcp"
    $out = Join-Path $Work 'host.out'

    function Start-Host([string]$File, [string[]]$Arguments = @(), [hashtable]$More = @{}) {
        Remove-Item -LiteralPath $out -ErrorAction SilentlyContinue
        $psi = [Diagnostics.ProcessStartInfo]::new($File)
        foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
        $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
        $psi.Environment['DOTNET_STARTUP_HOOKS'] = (Join-Path $hook 'ServiceStudioBridge.Hook.dll')
        $psi.Environment['LOCALAPPDATA'] = $studioRoot
        $psi.Environment['FAKE_HOST_OUT'] = $out
        foreach ($k in $More.Keys) { $psi.Environment[$k] = $More[$k] }
        $p = [Diagnostics.Process]::Start($psi)
        [void]$procs.Add($p)
        $p
    }
    function Stop-Host($p) { try { $p.Kill() } catch { }; $p.WaitForExit(5000) | Out-Null }
    function Listening { try { $c = [Net.Sockets.TcpClient]::new(); $c.Connect('127.0.0.1', $port); $c.Dispose(); $true } catch { $false } }
    # The host creates the file, then writes its line: wait for the line, not only the file (an empty read failed the .NET 8 check).
    function Host-Line {
        $deadline = (Get-Date).AddSeconds(10); $text = ''
        while ((Get-Date) -lt $deadline) {
            if (Test-Path -LiteralPath $out) { try { $text = [IO.File]::ReadAllText($out) } catch { $text = '' } }
            if ($text -match 'add-on loaded: (True|False)') { break }
            Start-Sleep -Milliseconds 100
        }
        $text
    }
    if (Listening) { throw "Port $port is already in use." }

    # Processes that aren't Service Studio, or that opt out, must not start oml studio.
    $p = Start-Host 'dotnet' @((Join-Path $Work 'host/ServiceStudio.dll'))
    $line = Host-Line; Start-Sleep -Seconds 1
    Check 'no oml studio in a process named dotnet' $false (Listening)
    Check 'the add-on is not even loaded there' $true ($line -match 'add-on loaded: False')
    Stop-Host $p
    $p = Start-Host (Join-Path $Work 'host/ServiceStudio.exe') @() @{ OML_STUDIO_DISABLE = '1' }
    $null = Host-Line; Start-Sleep -Seconds 1
    Check 'no oml studio with OML_STUDIO_DISABLE=1' $false (Listening)
    Stop-Host $p

    # DOTNET_STARTUP_HOOKS reaches apps on older runtimes too, and a hook that can't load stops them from starting.
    if (@(& dotnet --list-runtimes) -match '^Microsoft\.NETCore\.App 8\.') {
        Build (Join-Path $repo 'tests/fake-host/FakeHost.csproj') (Join-Path $Work 'host8') @('-f', 'net8.0')
        $p = Start-Host (Join-Path $Work 'host8/ServiceStudio.exe')
        $line = Host-Line; Start-Sleep -Seconds 1
        $started = -not $p.HasExited -and $line -match 'fake host'
        if (-not $started) { Write-Host "     .NET 8 host: exited $($p.HasExited)$(if ($p.HasExited) { " (exit code $($p.ExitCode))" }), its line: [$line]" }
        Check 'a .NET 8 app named ServiceStudio starts with the hook' $true $started
        Check 'no oml studio on .NET 8' $false (Listening)
        Stop-Host $p
    } else { Write-Host 'skip .NET 8 checks: no .NET 8 runtime installed' }

    # The real thing: a process named ServiceStudio.
    # A port that was free when it was picked can be taken before the host binds it (other suites run at once on this machine, and
    # the person's own Service Studio too): when the add-on's log says so, stop the host and start it again on another free port.
    for ($try = 1; $try -le 5; $try++) {
        $p = Start-Host (Join-Path $Work 'host/ServiceStudio.exe')
        $deadline = (Get-Date).AddSeconds(15)
        while (-not (Listening) -and (Get-Date) -lt $deadline) {
            if ((Get-Content -LiteralPath (Join-Path $studioHome 'studio.log') -Raw -ErrorAction SilentlyContinue) -match 'is already taken') { break }
            Start-Sleep -Milliseconds 200
        }
        if (Listening -or $try -eq 5 -or -not ((Get-Content -LiteralPath (Join-Path $studioHome 'studio.log') -Raw -ErrorAction SilentlyContinue) -match 'is already taken')) { break }
        Stop-Host $p
        Remove-Item -LiteralPath (Join-Path $studioHome 'studio.log') -Force -ErrorAction SilentlyContinue
        $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $probe.Start(); $port = $probe.LocalEndpoint.Port; $probe.Stop()
        Set-Content -LiteralPath (Join-Path $studioHome 'config.json') -Value "{ `"port`": $port }"
        $url = "http://127.0.0.1:$port/mcp"
    }
    if (-not (Listening)) { throw "oml studio never listened: $(Get-Content -LiteralPath (Join-Path $studioHome 'studio.log') -Raw -ErrorAction SilentlyContinue)" }
    Check 'host process still running' $false $p.HasExited
    Check 'the add-on loaded by the hook' $true ((Host-Line) -match 'add-on loaded: True')
    Check 'studio.log in the data folder' $true (Test-Path -LiteralPath (Join-Path $studioHome 'studio.log'))
    $acl = (& icacls (Join-Path $studioHome 'token')) -join "`n"
    Check 'token file readable by the user only' $true ($acl -match [regex]::Escape($env:USERNAME) -and $acl -notmatch 'Everyone|BUILTIN\\Users|Authenticated Users')
    $token = (Get-Content -LiteralPath (Join-Path $studioHome 'token') -Raw).Trim()

    function Send([string]$Method = 'POST', [string]$Body = '{}', [hashtable]$Headers = @{}, [string]$To = $url) {
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $To)
        if ($Method -eq 'POST') { $request.Content = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json') }
        foreach ($k in $Headers.Keys) { if ($k -eq 'Host') { $request.Headers.Host = $Headers[$k] } else { [void]$request.Headers.TryAddWithoutValidation($k, $Headers[$k]) } }
        $response = $http.Send($request)
        [pscustomobject]@{ Code = [int]$response.StatusCode; Text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() }
    }
    $auth = @{ Authorization = "Bearer $token" }
    $script:id = 0
    function Rpc([string]$Method, $Params) {
        $script:id++
        $body = @{ jsonrpc = '2.0'; id = $script:id; method = $Method } + $(if ($null -ne $Params) { @{ params = $Params } } else { @{} })
        (Send -Body ($body | ConvertTo-Json -Depth 10 -Compress) -Headers $auth).Text
    }
    function Tool([string]$Name, [hashtable]$Arguments = @{}) { Rpc 'tools/call' @{ name = $Name; arguments = $Arguments } }
    function IsError([string]$Text) { $Text -match '"isError":true' }

    Check 'no token -> 401' 401 (Send).Code
    Check 'wrong token -> 401' 401 (Send -Headers @{ Authorization = 'Bearer nope' }).Code
    Check 'browser Origin -> 403' 403 (Send -Headers @{ Authorization = "Bearer $token"; Origin = 'https://evil.example' }).Code
    $code = (Send -Headers @{ Authorization = "Bearer $token"; Host = "evil.example:$port" }).Code
    Check 'foreign Host refused' $true ($code -in 403, 404)
    Check 'GET -> 405' 405 (Send -Method 'GET' -Headers $auth).Code
    Check 'other path -> 404' 404 (Send -Method 'GET' -Headers $auth -To "http://127.0.0.1:$port/").Code
    Check 'notification -> 202' 202 (Send -Body '{"jsonrpc":"2.0","method":"notifications/initialized"}' -Headers $auth).Code
    Check 'bad JSON -> 400' 400 (Send -Body '{not json' -Headers $auth).Code

    $o = Rpc 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'smoke'; version = '0' } }
    Check 'initialize echoes a supported protocol' $true ($o -match '"protocolVersion":"2025-06-18"')
    Check 'initialize names the server oml-studio' $true ($o -match '"name":"oml-studio"')
    Check 'initialize says it never changes an OutSystems application' $true ($o -match 'never changes an OutSystems application')

    $list = (Rpc 'tools/list') | ConvertFrom-Json
    $tools = @($list.result.tools)
    Check 'tools/list has 31 tools' 31 $tools.Count
    foreach ($t in 'status', 'listApplications', 'listModules', 'getModuleVersions', 'getConsumers', 'getElementConsumers', 'searchPublicElements', 'getApplicationDependencies', 'listReferenceable', 'downloadModule', 'downloadModules', 'downloadApplication', 'openModule', 'closeModule', 'closeDialog', 'addDependency', 'uploadModules', 'layoutFlows', 'getFlowLayout', 'createApplication', 'updateApplication', 'createModule', 'cloneModule', 'moveModule', 'convertModule', 'setReferenceTenantIdentifier', 'getTrueChange', 'checkJavaScript', 'getApplicationApi', 'listChanges', 'forgetKept') {
        Check "tool $t listed" $true ($tools.name -contains $t)
    }
    Check 'sixteen tools are not read-only' 16 @($tools | Where-Object { -not $_.annotations.readOnlyHint }).Count
    Check 'open-module tools take a tabId, key or name' 11 ([regex]::Matches(($list | ConvertTo-Json -Depth 20), 'tabId, key or name').Count)
    $listText = $list | ConvertTo-Json -Depth 20
    Check 'the lists describe Studio''s ownership flags' $true ($listText -match 'IsSystemApplication' -and $listText -match 'IsProtectedModule')
    Check 'no tool text says bridge' $false ($listText -match '(?i)\bbridge\b')

    $o = Tool 'status'
    $status = (($o | ConvertFrom-Json).result.content[0].text) | ConvertFrom-Json
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo '../src/Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    Check 'status succeeds outside Service Studio' $false (IsError $o)
    Check 'status reports the missing presenter' $true ($o -match 'RuntimeImplementation isn')
    Check 'status reports oml''s version (OmlStudio)' $omlVersion $status.OmlStudio
    Check 'status shows the configured port' $port $status.Port
    Check 'status reports capabilities, cache, timings, ownership' $true ($null -ne $status.Capabilities.AddDependency -and $null -ne $status.Capabilities.Ownership -and $null -ne $status.Cache -and $null -ne $status.Timings)

    # Argument checks, then clean failures outside Service Studio; the write tools' guard lets the tool's own error through.
    $cases = @(
        @('listModules fails cleanly outside Service Studio', 'listModules', @{}, '"isError":true'),
        @('openModule fails cleanly', 'openModule', @{ module = 'X' }, '"isError":true'),
        @('closeModule needs the module', 'closeModule', @{}, 'module is required'),
        @('closeDialog needs a module or a title', 'closeDialog', @{}, 'Name the module whose tab has the dialog'),
        @('addDependency needs the element', 'addDependency', @{ module = 'X' }, 'element is required'),
        @('addDependency fails cleanly', 'addDependency', @{ module = 'X'; element = 'Y' }, '"isError":true'),
        @('uploadModules fails cleanly', 'uploadModules', @{}, '"isError":true'),
        @('layoutFlows needs the module', 'layoutFlows', @{}, 'module is required'),
        @('getFlowLayout needs the module', 'getFlowLayout', @{}, 'module is required'),
        @('getTrueChange needs the module', 'getTrueChange', @{}, 'module is required'),
        @('getTrueChange fails cleanly outside Service Studio', 'getTrueChange', @{ module = 'X' }, '"isError":true'),
        @('checkJavaScript fails cleanly outside Service Studio', 'checkJavaScript', @{ items = @('var a = 1;') }, '"isError":true'),
        @('downloadModule needs the module', 'downloadModule', @{}, 'module is required'),
        @('relative outputDir refused', 'downloadModule', @{ module = 'X'; outputDir = 'relative/dir' }, 'outputDir must be an absolute path'),
        @('downloadModules needs a selection', 'downloadModules', @{}, 'Pass applications'),
        @('downloadModules refuses a relative outputDir', 'downloadModules', @{ all = $true; outputDir = 'relative/dir' }, 'outputDir must be an absolute path'),
        @('downloadModules takes published or latest', 'downloadModules', @{ all = $true; version = '12' }, 'version must be'),
        @('downloadModules workers is a number', 'downloadModules', @{ all = $true; workers = 'lots' }, 'workers must be a whole number'),
        @('downloadModules reports an unknown job', 'downloadModules', @{ job = 'nosuchjob' }, 'No download job nosuchjob'),
        @('downloadApplication needs the application', 'downloadApplication', @{}, 'application is required'),
        @('downloadApplication refuses a relative outputDir', 'downloadApplication', @{ application = 'X'; outputDir = 'relative/dir' }, 'outputDir must be an absolute path'),
        @('forgetKept needs the time', 'forgetKept', @{}, 'before is required'),
        @('forgetKept refuses a text that is no time', 'forgetKept', @{ before = 'soon' }, 'before is a time such as'),
        @('forgetKept works outside Service Studio (nothing kept)', 'forgetKept', @{ before = '2026-12-04T10:00:00Z' }, 'Dropped'),
        @('getConsumers refuses one and several together', 'getConsumers', @{ module = 'X'; modules = 'Y' }, 'not both'),
        @('getElementConsumers refuses one and several together', 'getElementConsumers', @{ element = 'X'; elements = 'Y' }, 'not both'),
        @('getElementConsumers of several lists only', 'getElementConsumers', @{ elements = 'X,Y'; countUsages = $true }, 'elements lists consumers only'),
        @('getElementConsumers needs the element', 'getElementConsumers', @{}, 'element is required'),
        @('getElementConsumers refuses an unknown partKind', 'getElementConsumers', @{ element = 'Y'; part = 'Z'; partKind = 'Widget' }, 'partKind is Record, Attribute or Action'),
        @('getElementConsumers reports an unknown job', 'getElementConsumers', @{ job = 'nosuchjob' }, 'No search job nosuchjob'),
        @('non-numeric limit refused', 'listModules', @{ limit = 'lots' }, 'limit must be a whole number'),
        @('createApplication needs the kind', 'createApplication', @{ name = 'X' }, 'kind is required'),
        @('createApplication refuses an unknown kind', 'createApplication', @{ name = 'X'; kind = 'Blue' }, 'kind must be one of'),
        @('updateApplication needs a change', 'updateApplication', @{ application = 'X' }, 'Pass at least one of'),
        @('createModule needs the name', 'createModule', @{ application = 'X' }, 'name is required'),
        @('cloneModule needs the name', 'cloneModule', @{ module = 'X' }, 'name is required'),
        @('moveModule needs the application', 'moveModule', @{ module = 'X' }, 'application is required'),
        @('convertModule does not convert to Reactive', 'convertModule', @{ module = 'X'; to = 'Reactive' }, 'convert to Reactive'),
        @('setReferenceTenantIdentifier needs the value', 'setReferenceTenantIdentifier', @{ module = 'X'; producer = 'Y'; entity = 'Z' }, 'value is required')
    )
    foreach ($c in $cases) { Check $c[0] $true ((Tool $c[1] $c[2]) -match [regex]::Escape($c[3])) }
    Check 'unknown tool -> -32602' $true ((Tool 'deleteModule') -match '"code":-32602')
    Check 'unknown method -> -32601' $true ((Rpc 'resources/list') -match '"code":-32601')

    # The flow layout to the unit (layout-check): every node's position and every note's text over a fixed corpus of
    # flows, as positions.txt pins them. LAYOUT.md makes this layout the standard; a refactor must not move a node.
    Build (Join-Path $repo 'tests/layout-check/LayoutCheck.csproj') (Join-Path $Work 'layout')
    $layout = & (Join-Path $Work 'layout/LayoutCheck.exe') --golden (Join-Path $repo 'tests/layout-check/positions.txt') 2>&1
    if ($LASTEXITCODE -ne 0) { $layout | Select-Object -First 40 | ForEach-Object { Write-Host "$_" } }
    Check 'the flow layout places the corpus as positions.txt says' 0 $LASTEXITCODE
} finally {
    foreach ($p in $procs) { try { if (-not $p.HasExited) { $p.Kill() } } catch { } }
    $http.Dispose()
    if ($own) { Start-Sleep -Milliseconds 300; Remove-Item -LiteralPath $Work -Recurse -Force -ErrorAction SilentlyContinue }
}
Write-Host ''
if ($failures -eq 0) { Write-Host 'All checks passed.' } else { Write-Host "$failures check(s) failed."; exit 1 }
