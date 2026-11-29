# Live check of oml studio's bulk tools against the environment Service Studio is signed in to:
# downloadModules (files, manifest, unchanged on a second run), getConsumers of several modules and
# getElementConsumers of several elements. Downloads go to a temporary folder, removed at the end
# (-Keep leaves it for inspection). Nothing on the server is changed.
#
# Usage: pwsh -File studio/tests/bulk-roundtrip.ps1 [-Application <name>] [-Modules <a,b>] [-Keep]
#          [-Port 0] [-StudioHome <dir>]

param(
    [string]$Application,
    [string]$Modules,
    [switch]$Keep,
    [int]$Port = 0,
    [string]$StudioHome = $(if ($env:OML_STUDIO_HOME) { $env:OML_STUDIO_HOME } else { Join-Path $env:LOCALAPPDATA 'oml-cli/studio' })
)

$ErrorActionPreference = 'Stop'
$failures = 0
function Check([string]$Name, $Expected, $Actual) {
    if ($Expected -eq $Actual) { Write-Host "ok   $Name" } else { Write-Host "FAIL ${Name}: expected [$Expected], got [$Actual]"; $script:failures++ }
}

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

# Calls a tool, collecting a background job until its result comes back; returns its result and ms.
function Invoke-Tool([string]$Name, [hashtable]$Arguments = @{}) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $job = $null
    while ($true) {
        $a = if ($job) { @{ job = $job } } else { $Arguments }
        $r = Send-Rpc 'tools/call' @{ name = $Name; arguments = $a }
        if ($r.error) { throw "$Name failed: $($r.error.message)" }
        $text = ($r.result.content | Where-Object type -eq 'text' | ForEach-Object text) -join "`n"
        if ($r.result.isError) { throw "$Name failed: $text" }
        $json = $text | ConvertFrom-Json
        if ($json.Result.Job -and $json.Result.Status -in @('Searching', 'Downloading', 'Waiting')) {
            $job = $json.Result.Job
            Write-Host "     $($json.Result.Status) $($json.Result.Done)/$($json.Result.Of) ($($json.Result.Seconds) s), job $job"
            continue
        }

        return [pscustomobject]@{ Ms = $sw.ElapsedMilliseconds; Result = $json.Result; Json = $json; Text = $text }
    }
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) ("oml-studio-bulk-" + [System.Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null

try {
    Send-Rpc 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'bulk-roundtrip'; version = '1' } } | Out-Null
    $status = Invoke-Tool 'status'
    Write-Host "oml studio $($status.Json.OmlStudio), environment $($status.Json.Connections[0].Host)"

    $list = Invoke-Tool 'listModules' @{ limit = 2000; details = $true }
    $all = $list.Result.Items
    if (-not $Application -and -not $Modules) {
        # The smallest application with a module that has an OML: a quick, real download.
        $Application = $all | Where-Object Kind -eq 'Espace' | Group-Object ApplicationName | Sort-Object Count | Select-Object -First 1 -ExpandProperty Name
    }

    if ($Application) {
        $wanted = $all | Where-Object ApplicationName -eq $Application
        Write-Host "Application: $Application ($($wanted.Count) modules)"
        $first = Invoke-Tool 'downloadModules' @{ applications = $Application; outputDir = $work }
        Check 'every module selected was reached' $wanted.Count $first.Result.Reached
        Check 'no module failed' 0 $first.Result.Failed
        Check 'each module is downloaded, unchanged or skipped' $first.Result.Reached ($first.Result.Downloaded + $first.Result.Unchanged + $first.Result.Skipped)
        Check 'manifest written' $true (Test-Path (Join-Path $work 'oml-studio.json'))
        if ($first.Result.Downloaded -gt 0) {
            $manifest = Get-Content (Join-Path $work 'oml-studio.json') -Raw | ConvertFrom-Json
            $entry = $manifest.modules.PSObject.Properties | Select-Object -First 1
            Check 'manifest records a version' $true ($null -ne $entry.Value.versionId -and $entry.Value.versionId -ne 0)
            Check 'manifest records a hash' 64 $entry.Value.sha256.Length
            $file = Join-Path $work $entry.Value.file
            Check 'the file is where the manifest says' $true (Test-Path $file)
            Check 'the file is in its application subfolder' $true ($entry.Value.file -like "$Application/*")
            Check 'the bytes match the manifest' (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant() $entry.Value.sha256
        } else {
            Write-Host "     nothing downloadable in $Application (each row says why); pass -Application <name> with a published module"
        }
        Write-Host "     first run: $($first.Result.Downloaded) downloaded, $($first.Result.Skipped) skipped, $($first.Result.Bytes) bytes in $($first.Result.Seconds) s ($($first.Ms) ms to answer)"

        $second = Invoke-Tool 'downloadModules' @{ applications = $Application; outputDir = $work }
        Check 'second run downloads nothing' 0 $second.Result.Downloaded
        Check 'second run reports them unchanged' $first.Result.Downloaded $second.Result.Unchanged
        Write-Host "     second run: $($second.Result.Unchanged) unchanged in $($second.Result.Seconds) s ($($second.Ms) ms to answer)"

        $forced = Invoke-Tool 'downloadModules' @{ applications = $Application; outputDir = $work; changedOnly = $false }
        Check 'changedOnly false downloads again' $first.Result.Downloaded $forced.Result.Downloaded
        Write-Host "     forced run: $($forced.Result.Downloaded) downloaded in $($forced.Result.Seconds) s"

        if (-not $Modules) { $Modules = ($wanted | Where-Object Kind -eq 'Espace' | Select-Object -First 2 -ExpandProperty Name) -join ',' }
    }

    if ($Modules) {
        $names = $Modules -split ','
        $consumers = Invoke-Tool 'getConsumers' @{ modules = $Modules; limit = 50 }
        Check 'getConsumers answers for every module asked' $names.Count $consumers.Result.Reached
        Check 'each module has a consumer list' $true (@($consumers.Result.Modules.Items | Where-Object { $null -ne $_.Consumers }).Count -eq $names.Count)
        Write-Host "     getConsumers of $($names.Count): $($consumers.Ms) ms"

        $producer = $names[0]
        $elements = (Invoke-Tool 'searchPublicElements' @{ producer = $producer; limit = 3 }).Result.Items
        if ($elements.Count -ge 2) {
            $asked = ($elements | Select-Object -First 2 -ExpandProperty Name) -join ','
            $bulk = Invoke-Tool 'getElementConsumers' @{ elements = $asked; producer = $producer; limit = 50 }
            Check 'getElementConsumers answers for every element asked' 2 $bulk.Result.Reached
            Check 'no element failed' 0 $bulk.Result.Failed
            Write-Host "     getElementConsumers of 2 in ${producer}: $($bulk.Ms) ms (one producer load)"
            $one = Invoke-Tool 'getElementConsumers' @{ element = $elements[0].Name; producer = $producer; limit = 50 }
            Check 'a single call agrees with the bulk one' $one.Result.Consumers.Total $bulk.Result.Elements.Items[0].Consumers.Total
            Write-Host "     getElementConsumers of 1 (kept): $($one.Ms) ms"
        } else {
            Write-Host "skip getElementConsumers: $producer exposes fewer than two public elements"
        }
    }
}
finally {
    if ($Keep) { Write-Host "Kept: $work" } else { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
}

Write-Host ''
if ($failures -eq 0) { Write-Host 'All checks passed.' } else { Write-Host "$failures check(s) failed."; exit 1 }
