# Times oml studio's read-only calls against the environment Service Studio is signed in to, so a
# change can be measured before and after on the same environment. Nothing is written but this
# script's output; only the tools in $ReadOnly can be called.
#
# Usage: pwsh -File studio/tests/measure.ps1 [-Module <name>] [-Repeat 3] [-Refresh] [-Port 0] [-StudioHome <dir>]
#   -Repeat   how many times to run each call (the median is what to compare)
#   -Refresh  pass refresh: true, so every call fetches from the server instead of what oml studio keeps

param(
    [string]$Module,
    [int]$Repeat = 3,
    [switch]$Refresh,
    [int]$Port = 0,
    [string]$StudioHome = $(if ($env:OML_STUDIO_HOME) { $env:OML_STUDIO_HOME } else { Join-Path $env:LOCALAPPDATA 'oml-cli/studio' })
)

$ErrorActionPreference = 'Stop'
$ReadOnly = @('status', 'listApplications', 'listModules', 'getModuleVersions', 'getConsumers', 'searchPublicElements', 'getElementConsumers', 'getApplicationDependencies', 'listReferenceable')

$tokenFile = Join-Path $StudioHome 'token'
if (-not (Test-Path $tokenFile)) { throw "No token at ${tokenFile}: start Service Studio with oml studio start first." }
$token = (Get-Content $tokenFile -Raw).Trim()
if ($Port -eq 0) {
    $Port = 48720
    $cfg = Join-Path $StudioHome 'config.json'
    if (Test-Path $cfg) { $Port = (Get-Content $cfg -Raw | ConvertFrom-Json).port }
}
$url = "http://127.0.0.1:$Port/mcp"
$headers = @{ Authorization = "Bearer $token"; Accept = 'application/json, text/event-stream' }
$script:id = 0

function Send-Rpc([string]$Method, $Params) {
    $script:id++
    $body = @{ jsonrpc = '2.0'; id = $script:id; method = $Method; params = $Params } | ConvertTo-Json -Depth 20 -Compress
    Invoke-RestMethod -Uri $url -Method Post -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 300
}

function Invoke-Tool([string]$Name, [hashtable]$Arguments = @{}) {
    if ($ReadOnly -notcontains $Name) { throw "$Name is not on this script's read-only list." }
    if ($Refresh -and $Name -ne 'status') { $Arguments.refresh = $true }
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $r = Send-Rpc 'tools/call' @{ name = $Name; arguments = $Arguments }
    $ms = $sw.ElapsedMilliseconds
    $text = ($r.result.content | Where-Object type -eq 'text' | ForEach-Object text) -join "`n"
    if ($r.error) { throw "$Name failed: $($r.error.message)" }
    if ($r.result.isError) { throw "$Name failed: $text" }
    return [pscustomobject]@{ Ms = $ms; Json = ($text | ConvertFrom-Json); Text = $text }
}

function Median($values) {
    $sorted = @($values | Sort-Object)
    return $sorted[[int][Math]::Floor($sorted.Count / 2)]
}

Send-Rpc 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'measure'; version = '1' } } | Out-Null
$status = Invoke-Tool 'status'
Write-Host "oml studio $($status.Json.OmlStudio) on Service Studio $($status.Json.ServiceStudio), port $Port, repeat $Repeat$(if ($Refresh) { ', refresh: true' } else { '' })"
Write-Host "Environment: $($status.Json.Connections[0].Host)"

# A module to ask about: the one named, else the first the environment lists.
$list = Invoke-Tool 'listModules' @{ limit = 5 }
if (-not $Module) { $Module = $list.Json.Result.Items[0].Name }
if (-not $Module) { throw 'No module to measure with: pass -Module <name>.' }
$elements = Invoke-Tool 'searchPublicElements' @{ producer = $Module; limit = 5 }
$element = $elements.Json.Result.Items | Select-Object -First 1
$application = $list.Json.Result.Items[0].ApplicationName

$calls = @(
    @{ Name = 'status'; Args = @{} },
    @{ Name = 'listApplications'; Args = @{ limit = 20 } },
    @{ Name = 'listModules'; Args = @{ limit = 20 } },
    @{ Name = 'listModules (all)'; Args = @{ limit = 2000 }; Tool = 'listModules' },
    @{ Name = 'getModuleVersions'; Args = @{ module = $Module; limit = 5 } },
    @{ Name = 'getConsumers'; Args = @{ module = $Module; limit = 10 } },
    @{ Name = 'searchPublicElements'; Args = @{ producer = $Module; limit = 10 } },
    @{ Name = 'getApplicationDependencies'; Args = @{ application = $application } },
    @{ Name = 'listReferenceable'; Args = @{ module = $Module; limit = 10 } }
)
if ($element) {
    $a = @{ element = $element.Name; limit = 10 }
    if ($element.Producer) { $a.producer = $element.Producer }
    if ($element.Kind) { $a.kind = $element.Kind }
    $calls += @{ Name = 'getElementConsumers'; Args = $a }
}

$results = @()
foreach ($call in $calls) {
    $times = @()
    $last = $null
    for ($i = 0; $i -lt $Repeat; $i++) {
        $last = Invoke-Tool ($call.Tool ?? $call.Name) $call.Args
        $times += $last.Ms
    }

    $age = if ($last.Json.Result) { $last.Json.Result.CacheAgeSeconds } else { $null }
    $results += [pscustomobject]@{
        Call   = $call.Name
        Median = (Median $times)
        Each   = ($times -join ', ')
        Cache  = $(if ($null -ne $age) { "${age}s" } else { 'fresh' })
    }
}

Write-Host ''
$results | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
Write-Host 'Server calls oml studio made last (status.Timings), newest first:'
$after = Invoke-Tool 'status'
$after.Json.Timings.Calls | Select-Object -First 12 | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
