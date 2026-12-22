# oml dashboard, end to end: start it on a free port, check the security rules, call each kind of endpoint, then stop it.
# With Edge or Chrome installed it also takes light and dark screenshots of three pages into $Tmp and checks that the
# page reported no JavaScript error (theme.js counts them on <html data-js-errors>), read from the dumped DOM.
param([string]$Oml = "$PSScriptRoot\..\src\bin\Release\net10.0\oml.exe", [string]$Tmp = "$PSScriptRoot\..\tmp", [switch]$KeepTmp)   # -KeepTmp: keep the work folder (screenshots) for a look
$ErrorActionPreference = 'Stop'
$Tmp = [IO.Path]::GetFullPath($Tmp)
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($KeepTmp) { $global:TestKeepWork = $true }
# Own fresh folder (the media fixture below has a junction, so nothing may be left behind for the next run).
$Tmp = New-TestFolder $Tmp 'dashboard'
try {
function Require($condition, $message) { if (!$condition) { throw $message } }

# A raw request, so the Host and Origin headers are exactly what the test says.
function Raw([int]$Port, [string]$Path, [hashtable]$Headers, [string]$Method = 'GET') {
    $client = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
    try {
        $client.ReceiveTimeout = 10000
        $stream = $client.GetStream()
        $lines = @("$Method $Path HTTP/1.1") + @($Headers.GetEnumerator() | ForEach-Object { "$($_.Key): $($_.Value)" }) + @('Content-Length: 0', 'Connection: close', '', '')
        $bytes = [Text.Encoding]::ASCII.GetBytes($lines -join "`r`n")
        $stream.Write($bytes, 0, $bytes.Length)
        $status = [IO.StreamReader]::new($stream).ReadLine()
        return [int]($status -split ' ')[1]
    } finally { $client.Close() }
}

# A module with blocks and a screen to read (tests/ui-sample.json, a fixture shared with reapply-check).
$id = [guid]::NewGuid().ToString('N').Substring(0, 8)
$blank = Join-Path $Tmp "dash-$id-blank.oml"
$module = Join-Path $Tmp "dash-$id.oml"
& $Oml new $blank --name DashCheck --kind CrossDevice | Out-Null
$applied = & $Oml apply $blank (Join-Path $PSScriptRoot 'ui-sample.json') $module | ConvertFrom-Json
Require ($LASTEXITCODE -eq 0 -and $applied.saved) 'Dashboard fixture did not apply'
# Fixtures for test bdd: a stand-in BDDFramework and a module with public server actions (as test-scaffold-check).
function Build-Fixture($name, $fixture) {
    $b = Join-Path $Tmp "dash-$id-$name-blank.oml"; $o = Join-Path $Tmp "dash-$id-$name.oml"
    & $Oml new $b --name $name --kind CrossDevice | Out-Null
    $r = & $Oml apply $b (Join-Path $PSScriptRoot $fixture) $o | ConvertFrom-Json
    Require ($LASTEXITCODE -eq 0 -and $r.saved) "Dashboard fixture $name did not apply"
    $o
}
$bdd = Build-Fixture 'BDDFramework' 'bdd-standin.json'
$producer = Build-Fixture 'OrderCore' 'bdd-producer.json'
$browser = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe", "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe") | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

# A short download life, so the expiry of a /download id is checked without waiting 10 minutes. 45 s, not 15: under a
# full suite the architecture action's own download (fetched right after the action) expired before it was read.
$downloadSeconds = 45   # passed to the dashboard as the hidden --download-seconds option
$out = Join-Path $Tmp "dash-$id.out"
# Service Studio's session token (see src/Core/StudioLink/Studio.cs): creating it shows an "Allow AI agent to connect?" dialog in
# Service Studio. The dashboard must never do that on its own, so this check never calls `studio` or `pull`, and the
# token files must be exactly as they were after the Home page and the doctor endpoint ran.
# The dashboard gets its own TEMP: its upload folders and any session token it made would be there, apart from other runs.
$dashTemp = Join-Path $Tmp "dash-$id-temp"; New-Item -ItemType Directory -Force $dashTemp | Out-Null
$tokenFolder = Join-Path $dashTemp 'oml-cli'
function Token-State { @(Get-ChildItem $tokenFolder -Filter 'studio-token-*' -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name)|$($_.LastWriteTimeUtc.Ticks)" }) -join ';' }
$tokensBefore = Token-State
# doctor sends an MCP initialize; the start project's config (outsystems.mcpServer, below) names a closed port, which keeps it away from a real Service Studio.
# All of oml's own state is in oml-cli under LOCALAPPDATA: a scratch one for this check (restored at the end), so nothing of the
# person's is read or written. Its record of the last Service Studio checked (studio-canary.json) is absent, so the doctor line for
# it stays out and the page says so; the permit file (studio-permit.json) is written by the check itself, never by the dashboard.
$localSaved = $env:LOCALAPPDATA; $env:LOCALAPPDATA = Join-Path $Tmp "dash-$id-localappdata"
$omlLocal = Join-Path $env:LOCALAPPDATA 'oml-cli'
$canaryFile = Join-Path $omlLocal 'studio-canary.json'
$permitFile = Join-Path $omlLocal 'studio-permit.json'
# oml studio's home (token, port) is oml-cli\studio: an empty folder, so the canary's "Check now" finds no oml studio and asks no real one.
New-Item -ItemType Directory -Force (Join-Path $omlLocal 'studio') | Out-Null
# The old per-user config (APPDATA\oml-cli\oml-config.json) the dashboard's oml commands may name: a scratch APPDATA, never the person's.
$appDataSaved = $env:APPDATA; $env:APPDATA = Join-Path $Tmp "dash-$id-appdata"
$savedTemp = $env:TEMP, $env:TMP; $env:TEMP = $dashTemp; $env:TMP = $dashTemp
# Application maps (the Impact page builds one): oml-cli\maps of this check's LOCALAPPDATA, never the person's own maps.
# Code mode: a project with one finished program and one that waits for an approval of `oml publish`.
$codeProject = Join-Path $Tmp "dash-$id-code"
$executions = Join-Path $codeProject '.oml\codemode\executions'
New-Item -ItemType Directory -Force $executions | Out-Null
# An empty .oml/codemode.json marks it as a project, even inside another project (the repo's own tmp/).
Set-Content -LiteralPath (Join-Path $codeProject '.oml\codemode.json') -Value '{}' -Encoding utf8NoBOM
Set-Content -LiteralPath (Join-Path $executions 'ex_20261123T091502000001_a1b2.jsonl') -Encoding UTF8 -Value @(
    '{"type":"start","id":"ex_20261123T091502000001_a1b2","agent":"claude","code":"call(\"oml.gated\", {\"args\": [\"publish\", \"C:/Work/Orders.oml\"]})","ts":"2026-11-23T09:15:02Z"}',
    '{"type":"pass_start","pass":1}',
    '{"type":"call","seq":1,"kind":"tool","name":"oml.read","args":{"args":["stats","C:/Work/Orders.oml"]},"state":"applied"}',
    '{"type":"call","seq":2,"kind":"tool","name":"oml.gated","args":{"args":["publish","C:/Work/Orders.oml"]},"state":"pending"}',
    '{"type":"pass_end","pass":1,"status":"paused"}')
Set-Content -LiteralPath (Join-Path $executions 'ex_20261123T083010000001_c3d4.jsonl') -Encoding UTF8 -Value @(
    '{"type":"start","id":"ex_20261123T083010000001_c3d4","agent":"claude","code":"print(1)","ts":"2026-11-23T08:30:10Z"}',
    '{"type":"call","seq":1,"kind":"tool","name":"oml.read","args":{"args":["version"]},"state":"error"}',
    '{"type":"end","status":"completed"}')
# Settings page and log clearing: the dashboard starts in a project of its own; the recent projects come from a file of
# this check (oml-cli\projects.json of its LOCALAPPDATA): a project, the code-mode project, and a folder that is gone (it must drop out).
# The usage log is this check's own %LOCALAPPDATA%\oml-cli\usage.jsonl (a scratch LOCALAPPDATA) with its rotated .1 file and a file beside them that is not a log.
$startProject = Join-Path $Tmp "dash-$id-start"; $recentProject = Join-Path $Tmp "dash-$id-recent"
# Every project of this check says warm off and usage.log off (the dashboard's own commands run in them; the default of both is on);
# the start project also says where Service Studio's MCP server is (nothing there, so doctor never reaches a real one).
foreach ($p in $startProject, $recentProject, $codeProject) {
    New-Item -ItemType Directory -Force (Join-Path $p '.oml') | Out-Null
    $mcp = if ($p -eq $startProject) { ', "outsystems": { "mcpServer": "http://127.0.0.1:9/mcp" }' } else { '' }
    $logOn = if ($p -eq $startProject) { 'true' } else { 'false' }   # the dashboard runs in the start project: its usage log is the scratch one, on
    Set-Content -LiteralPath (Join-Path $p '.oml\oml-config.json') -Value ('{ "version": 1, "performance": { "warm": false }, "usage": { "log": ' + $logOn + ' }' + $mcp + ' }') -Encoding utf8NoBOM
}
$memoryLog = Join-Path $startProject '.oml\memory\memory.log'; New-Item -ItemType Directory -Force (Split-Path $memoryLog) | Out-Null; Set-Content -LiteralPath $memoryLog -Value 'data, never cleared'
$recentFile = Join-Path $omlLocal 'projects.json'
@{ version = 1; projects = @($recentProject, (Join-Path $Tmp "dash-$id-gone"), $codeProject) } | ConvertTo-Json | Set-Content -LiteralPath $recentFile -Encoding utf8NoBOM
$logFolder = $omlLocal
$usageLog = Join-Path $logFolder 'usage.jsonl'
# Usage numbers are this project's unless the page asks for all projects: the log keeps module file names only, so a
# line counts for the project when it names an .oml file under the project folder (DashOrders.oml is one; the other
# line names no module).
Copy-Item -LiteralPath $module -Destination (Join-Path $startProject 'DashOrders.oml')
Set-Content -LiteralPath $usageLog -Value @('{"ts":"2026-11-23T09:15:02.000Z","cmd":"inspect","exit":0,"ms":12,"bytes":100}',
    '{"ts":"2026-11-23T09:16:02.000Z","cmd":"check","exit":0,"ms":12,"bytes":100,"module":"DashOrders.oml"}') -Encoding utf8NoBOM
Set-Content -LiteralPath "$usageLog.1" -Value '{"ts":"2026-11-22T09:15:02.000Z","cmd":"stats","exit":0,"ms":12,"bytes":100}' -Encoding utf8NoBOM
Set-Content -LiteralPath (Join-Path $logFolder 'keep.txt') -Value 'not a log'
# --module (used by the Explorer entry "oml: Open in dashboard") adds #/check?module=<path> to the address.
$process = Start-Process -FilePath $Oml -ArgumentList 'dashboard', '--no-open', '--download-seconds', $downloadSeconds, '--module', "`"$module`"" -WorkingDirectory $startProject -RedirectStandardOutput $out -RedirectStandardError "$out.err" -PassThru -WindowStyle Hidden
$null = $process.Handle # without this, ExitCode stays empty after the process ends
$env:TEMP, $env:TMP = $savedTemp
try {
    $first = $null
    for ($i = 0; $i -lt 100 -and -not $first; $i++) {
        Start-Sleep -Milliseconds 200
        if (Test-Path $out) { $line = Get-Content $out -TotalCount 1 -ErrorAction SilentlyContinue; if ($line) { $first = $line | ConvertFrom-Json } }
        Require (-not $process.HasExited) "oml dashboard ended early: $(Get-Content "$out.err" -Raw -ErrorAction SilentlyContinue)"
    }
    Require $first 'oml dashboard printed no address'
    $url = [uri]$first.url
    $port = $url.Port
    $key = [Web.HttpUtility]::ParseQueryString($url.Query)['key']
    Require ($url.Host -eq '127.0.0.1' -and $key.Length -ge 32) "Unexpected address $($first.url)"
    Require ($first.url.EndsWith('#/check?module=' + [uri]::EscapeDataString($module), [StringComparison]::Ordinal)) "--module not in the address: $($first.url)"
    $base = "http://127.0.0.1:$port"

    # Listening on 127.0.0.1 only.
    $listen = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)
    Require ($listen.Count -ge 1 -and @($listen | Where-Object { $_.LocalAddress -ne '127.0.0.1' }).Count -eq 0) "Listens on: $($listen.LocalAddress -join ', ')"

    # Key, Host and Origin.
    $hostHeader = "127.0.0.1:$port"
    Require ((Raw $port '/api/info' @{ Host = $hostHeader }) -eq 403) 'API without key must be 403'
    Require ((Raw $port '/api/info' @{ Host = $hostHeader; 'X-Oml-Key' = 'wrong' }) -eq 403) 'API with a wrong key must be 403'
    Require ((Raw $port '/api/info' @{ Host = $hostHeader; 'X-Oml-Key' = $key }) -eq 200) 'API with the key must be 200'
    Require ((Raw $port '/api/info' @{ Host = "evil.example:$port"; 'X-Oml-Key' = $key }) -eq 403) 'Wrong Host must be 403'
    Require ((Raw $port '/api/info' @{ Host = "localhost:$port"; 'X-Oml-Key' = $key }) -eq 200) 'localhost Host must work'
    Require ((Raw $port '/api/info' @{ Host = $hostHeader; 'X-Oml-Key' = $key; Origin = 'http://evil.example' }) -eq 403) 'Cross-origin request must be 403'
    Require ((Raw $port '/api/info' @{ Host = $hostHeader; 'X-Oml-Key' = $key } 'OPTIONS') -eq 403) 'OPTIONS (CORS preflight) must be 403'
    Require ((Raw $port '/' @{ Host = $hostHeader }) -eq 403) 'The page without its key must be 403'
    $page = Invoke-WebRequest "$base/?key=$key" -UseBasicParsing
    Require ($page.StatusCode -eq 200 -and $page.Headers['Content-Security-Policy'] -match "script-src 'self'" -and -not $page.Headers['Access-Control-Allow-Origin']) 'Page headers'

    $headers = @{ 'X-Oml-Key' = $key }
    function Api([string]$Path, $Body) {
        if ($null -eq $Body) { return Invoke-RestMethod "$base/api/$Path" -Headers $headers }
        return Invoke-RestMethod "$base/api/$Path" -Method Post -Headers $headers -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 6 -Compress)
    }

    # Read endpoints.
    $doctor = Api 'doctor'
    Require ($doctor.code -in 0, 1 -and @($doctor.output.checks).Count -eq 7 -and $doctor.cli -eq 'oml doctor' -and $doctor.checkedAt) 'doctor endpoint'
    # Home must not reach Service Studio on every load: the result is kept for the run until "Check again" (fresh=1).
    Require ($doctor.run -ge 1 -and (Api 'doctor').run -eq $doctor.run) 'doctor must answer from the kept result'
    Require ((Api 'doctor?fresh=1').run -gt $doctor.run) 'doctor?fresh=1 must run doctor again'
    # The Home page's Service Studio update card reads oml's own record (no call to Service Studio): none yet here.
    $canary = Api 'studio/canary'
    Require ($canary.code -eq 0 -and $canary.output.checked -eq $false -and $canary.cli -eq 'oml studio status' -and $canary.output.next -match 'oml studio status') 'studio/canary endpoint with no record'
    # "Check now" runs oml studio status in the launcher, as on the command line (Core has no such verb): no oml studio
    # here, so it answers not ready with the last record and writes none.
    $check = Api 'studio/canary' @{}
    Require ($check.code -eq 2 -and $check.output.ready -eq $false -and $check.output.error -match 'oml studio is not running' -and $check.output.lastCheck.checked -eq $false -and $check.cli -eq 'oml studio status') "studio/canary check now: $($check | ConvertTo-Json -Compress -Depth 5)"
    Require (-not (Test-Path $canaryFile)) 'studio/canary check now wrote a record without oml studio'
    # The home page's agent permit card reads oml studio permit (read only): none here, then one the file holds; it cannot be changed through the dashboard.
    $permit = Api 'studio/permit'
    Require ($permit.code -eq 0 -and $permit.output.permit -eq $false -and $permit.cli -eq 'oml studio permit' -and $permit.output.next -match 'oml studio permit --until') 'studio/permit endpoint with no permit'
    $later = [datetime]::UtcNow.AddHours(2)
    @{ environment = 'dash.example.com'; untilUtc = $later.ToString('o'); createdUtc = [datetime]::UtcNow.AddMinutes(-5).ToString('o'); user = 'u'; machine = 'm' } | ConvertTo-Json | Set-Content -LiteralPath $permitFile -Encoding utf8NoBOM
    $permit = Api 'studio/permit'
    Require ($permit.output.permit -eq $true -and $permit.output.environment -eq 'dash.example.com' -and $permit.output.minutesLeft -ge 118 -and $permit.output.launches -eq 0) "studio/permit endpoint with a permit: $($permit | ConvertTo-Json -Compress -Depth 4)"
    $changed = $false; try { $null = Api 'studio/permit' @{ environment = 'other.example.com'; until = '23:59' } } catch { $changed = $true }
    Require ($changed -and (Get-Content -LiteralPath $permitFile -Raw) -match 'dash.example.com') 'the dashboard must not make or change a permit'
    Remove-Item -LiteralPath $permitFile -Force
    $queue = Api 'queue'
    Require ($null -ne $queue.waiting -and $queue.PSObject.Properties.Name -contains 'running') "queue endpoint: $($queue | ConvertTo-Json -Compress)"
    $inspect = Api 'inspect' @{ path = $module }
    Require ($inspect.code -eq 0 -and $inspect.output.blocks.name -contains 'PvCard' -and $inspect.cli -like 'oml inspect *--own') 'inspect endpoint'
    $describe = Api 'describe' @{ path = $module; name = 'PvCard' }
    Require ($describe.code -eq 0 -and $describe.output.text -match 'Block PvCard') 'describe endpoint'
    $find = Api 'find' @{ name = 'Pv*'; path = $module }
    Require ($find.code -eq 0 -and @($find.output.matches).Count -ge 3) 'find endpoint'
    $schema = Api 'spec/schema'
    Require ($schema.code -eq 0 -and $schema.output.properties.entities) 'spec schema endpoint'
    $recipes = Api 'recipes'
    Require (@($recipes.recipes).Count -ge 10 -and $recipes.recipes[0].description) 'recipes endpoint'
    $rules = Api 'doc/rules'
    Require ($rules.markdown -match 'Rules for agents') 'rules endpoint'
    $checklist = Api 'doc/checklist'
    Require ($checklist.markdown -match '^# UI checklist') 'checklist endpoint'
    Require ((Api 'doc/best-practices').markdown -match '^# ') 'best practices endpoint'
    # The learn and upskill endpoints are not part of the dashboard: they answer 404.
    foreach ($gone in 'evolve', 'evolve/report', 'upskill') {
        foreach ($method in 'GET', 'POST') {
            try { Invoke-WebRequest "$base/api/$gone" -Method $method -Headers $headers -UseBasicParsing | Out-Null; throw "$method $gone answered" }
            catch { Require ($_.Exception.Response.StatusCode.value__ -eq 404) "$method /api/$gone must be 404: $_" }
        }
    }
    $info = Api 'info'
    Require ($info.project -eq $startProject) "info: $($info | ConvertTo-Json -Compress)"
    $code = Api "code?dir=$([uri]::EscapeDataString($codeProject))"
    Require ($code.folder -eq $codeProject -and @($code.programs).Count -eq 2 -and $code.programs[0].status -eq 'paused' -and $code.programs[0].pending[0].command -eq 'oml publish C:/Work/Orders.oml' -and
        $code.programs[0].calls -eq 2 -and $code.programs[1].status -eq 'completed' -and $code.programs[1].failed -eq 1) "code endpoint: $($code | ConvertTo-Json -Depth 5 -Compress)"
    $overview = Api 'overview'
    Require ($null -eq $overview.PSObject.Properties['score'] -and $overview.log.enabled -eq $true) "overview: $($overview | ConvertTo-Json -Depth 4 -Compress)"
    # Usage numbers: this project by default (the commands on its modules), every project with ?scope=all.
    Require ($overview.log.scope -eq 'project' -and $overview.log.modules -eq 1 -and $overview.log.project -eq $startProject -and (Api 'overview?scope=all').log.scope -eq 'all') "overview scope: $($overview.log | ConvertTo-Json -Compress)"
    $mine = Api 'log'; $everyone = Api 'log?scope=all'
    Require ($mine.scope -eq 'project' -and @($mine.lines).Count -ge 1 -and @($mine.lines | Where-Object { $_.module -ne 'DashOrders.oml' }).Count -eq 0 -and
        $everyone.scope -eq 'all' -and @($everyone.lines).Count -gt @($mine.lines).Count -and $mine.allCount -eq @($everyone.lines).Count) "log scope: project $(@($mine.lines).Count) of $($mine.allCount), all $(@($everyone.lines).Count)"
    # Waiting programs reach Home with the approve command's id; approving stays in a terminal (no endpoint, below).
    $codeHome = Api "overview"
    Require ($null -ne $codeHome.code.paused) "overview.code.paused missing: $($codeHome.code | ConvertTo-Json -Compress)"
    Write-Host 'ok   dashboard: learn and upskill endpoints 404; code-mode programs; Home overview; usage scoped to the project with an all-projects switch'

    # The folder picker: GET fs lists places, then one folder's subfolders and the asked file kinds. Read only, no POST,
    # hidden entries only with hidden=1, the path normalized (".." cannot hide where it lands), and network, device,
    # stream, wildcard and relative paths refused.
    $places = Api 'fs'
    Require (@($places.places | Where-Object { $_.kind -eq 'project' -and $_.path -eq $startProject }).Count -eq 1 -and @($places.places | Where-Object kind -eq 'drive').Count -ge 1) "fs places: $($places | ConvertTo-Json -Depth 3 -Compress)"
    $pick = Join-Path $Tmp "dash-$id-pick"
    New-Item -ItemType Directory -Force (Join-Path $pick 'sub'), (Join-Path $pick 'secret') | Out-Null
    (Get-Item (Join-Path $pick 'secret')).Attributes = 'Directory,Hidden'
    Copy-Item -LiteralPath $module (Join-Path $pick 'A.oml'); Set-Content -LiteralPath (Join-Path $pick 'notes.txt') -Value 'x'; Set-Content -LiteralPath (Join-Path $pick 'tool.exe') -Value 'x'
    $pickBefore = @(Get-ChildItem -LiteralPath $pick -Recurse -Force | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join ';'
    $listed = Api "fs?path=$([uri]::EscapeDataString($pick))&types=oml"
    Require ($listed.path -eq $pick -and (@($listed.folders.name) -join ',') -eq 'sub' -and (@($listed.files.name) -join ',') -eq 'A.oml' -and $listed.parent -eq $Tmp) "fs listing: $($listed | ConvertTo-Json -Depth 3 -Compress)"
    $withHidden = Api "fs?path=$([uri]::EscapeDataString($pick))&types=oml,txt&hidden=1"
    Require ((@($withHidden.folders.name) -join ',') -eq 'secret,sub' -and (@($withHidden.files.name) -join ',') -eq 'A.oml,notes.txt') "fs with hidden: $($withHidden | ConvertTo-Json -Depth 3 -Compress)"
    $climbed = Api "fs?path=$([uri]::EscapeDataString((Join-Path $pick 'sub\..\..')))"
    Require ($climbed.path -eq $Tmp -and $climbed.path -notmatch '\.\.') "fs must normalize '..': $($climbed.path)"
    foreach ($bad in '\\localhost\c$', '\\?\C:\', '//localhost/c$', "$pick\A.oml:stream", "$pick\*", 'relative\folder', 'C:', '-x', (Join-Path $pick 'missing')) {
        try { Api "fs?path=$([uri]::EscapeDataString($bad))" | Out-Null; throw "fs accepted '$bad'" }
        catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "fs must refuse '$bad' with 400: $_" }
    }
    try { Api "fs?path=$([uri]::EscapeDataString($pick))&types=exe" | Out-Null; throw 'fs listed .exe files' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "fs must refuse types=exe: $_" }
    try { Invoke-WebRequest "$base/api/fs?path=$([uri]::EscapeDataString($pick))" -Method Post -Headers $headers -UseBasicParsing | Out-Null; throw 'POST fs answered' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 404) "POST fs must be 404: $_" }
    Require ((@(Get-ChildItem -LiteralPath $pick -Recurse -Force | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join ';') -eq $pickBefore) 'fs changed the folder it listed'
    Write-Host 'ok   dashboard: folder picker (places, subfolders, asked kinds, hidden only on request, .. normalized, bad paths refused, read only)'

    # Ready prompts: exactly four, First, Update, Continue and Compact, each with its text below the line.
    $prompts = Api 'prompts'
    Require ((@($prompts.prompts.id) -join ',') -eq 'first,update,continue,compact' -and @($prompts.prompts | Where-Object { $_.missing -or $_.text.Length -lt 200 }).Count -eq 0 -and
        $prompts.prompts[2].file -eq 'ContinuePrompt.md' -and $prompts.prompts[0].text -notmatch '^# ') "prompts: $($prompts.prompts | Select-Object id, file, missing | ConvertTo-Json -Compress)"
    Write-Host 'ok   dashboard: ready prompts are exactly First, Update, Continue and Compact'

    # Memories: the records of a project's memory; an edit adds a record that supersedes the old one; a secret is
    # refused before anything runs; a retraction; memory.write off makes the page read only and refuses edits.
    $memProject = Join-Path $Tmp "dash-$id-memory"; New-Item -ItemType Directory -Force $memProject | Out-Null
    & $Oml memory init --dir $memProject --force | Out-Null
    & $Oml memory add 'Orders are saved by OrderCore.Order_Save' --kind fact --why 'read in the flow' --module OrderCore --dir $memProject | Out-Null
    & $Oml memory add 'Payments go through the PSP adapter' --kind decision --dir $memProject | Out-Null
    $mem = Api "memory?dir=$([uri]::EscapeDataString($memProject))"
    Require ($mem.exists -and @($mem.records).Count -eq 2 -and $null -eq $mem.readOnly -and ($mem.records | Where-Object id -eq 0).why -eq 'read in the flow' -and ($mem.records | Where-Object id -eq 0).scope -eq 'OrderCore') "memory list: $($mem | ConvertTo-Json -Depth 4 -Compress)"
    $edited = Api 'memory/edit' @{ dir = $memProject; id = 0; text = 'Orders are saved by OrderCore.Order_Save, then audited'; why = 'read again' }
    Require ($edited.code -eq 0 -and $edited.output.superseded -eq 0 -and $edited.cli -like 'oml memory add *--supersedes 0*') "memory edit: $($edited | ConvertTo-Json -Depth 4 -Compress)"
    $after = Api "memory?dir=$([uri]::EscapeDataString($memProject))"
    $all = Api "memory?dir=$([uri]::EscapeDataString($memProject))&all=1"
    Require (@($after.records).Count -eq 2 -and ($after.records | Where-Object { $_.text -match 'then audited' }).scope -eq 'OrderCore' -and ($all.records | Where-Object id -eq 0).status -eq 'superseded') "memory after the edit: $($all | ConvertTo-Json -Depth 4 -Compress)"
    $logBytes = (Get-Item -LiteralPath (Join-Path $memProject '.oml\memory\memory.wal')).Length
    foreach ($bad in @(@{ dir = $memProject; id = 1; text = 'use AKIA' + 'IOSFODNN7EXAMPLE for the bucket' }, @{ dir = $memProject; id = 1; text = 'fine'; why = 'key AKIA' + 'IOSFODNN7EXAMPLE' },
            @{ dir = $memProject; id = 1; text = '--kind' }, @{ dir = $memProject; id = 0; text = 'again' }, @{ dir = $memProject; id = 99; text = 'x' }, @{ dir = $memProject; text = 'x' })) {
        # Refused by the page's checks (400), or by oml memory itself (record 0 is already superseded: exit 1).
        $r = try { Api 'memory/edit' $bad } catch { if ($_.Exception.Response.StatusCode.value__ -eq 400) { $null } else { throw } }
        Require ($null -eq $r -or $r.code -ne 0) "memory/edit accepted $($bad | ConvertTo-Json -Compress)"
    }
    Require ((Get-Item -LiteralPath (Join-Path $memProject '.oml\memory\memory.wal')).Length -eq $logBytes) 'a refused memory edit wrote a record'
    $retracted = Api 'memory/retract' @{ dir = $memProject; id = 1; why = 'the adapter was replaced' }
    Require ($retracted.code -eq 0 -and $retracted.output.retracted -eq 1 -and @((Api "memory?dir=$([uri]::EscapeDataString($memProject))").records).Count -eq 1) "memory retract: $($retracted | ConvertTo-Json -Depth 4 -Compress)"
    Set-Content -LiteralPath (Join-Path $memProject '.oml\oml-config.json') -Value '{ "version": 1, "memory": { "write": false }, "performance": { "warm": false }, "usage": { "log": false } }' -Encoding utf8NoBOM
    $readOnly = Api "memory?dir=$([uri]::EscapeDataString($memProject))"
    Require ($readOnly.readOnly -match 'memory\.write') "memory with memory.write off: $($readOnly | ConvertTo-Json -Depth 3 -Compress)"
    $logBytes = (Get-Item -LiteralPath (Join-Path $memProject '.oml\memory\memory.wal')).Length
    foreach ($call in @(@('memory/edit', @{ dir = $memProject; id = 2; text = 'changed while off' }), @('memory/retract', @{ dir = $memProject; id = 2; why = 'off' }))) {
        try { Api $call[0] $call[1] | Out-Null; throw "$($call[0]) ran with memory.write off" }
        catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400 -and $_.ErrorDetails.Message -match 'memory\.write') "$($call[0]) with memory.write off: $_" }
    }
    Require ((Get-Item -LiteralPath (Join-Path $memProject '.oml\memory\memory.wal')).Length -eq $logBytes) 'memory.write off: a record was written'
    Write-Host 'ok   dashboard: memories (list with why and scope, edit supersedes, secrets refused, retract, memory.write off refuses)'

    # Impact: the page builds the map of the picked module's folder itself (oml-cli\maps of this check's LOCALAPPDATA), then traces one
    # element. The start project's own .oml/map.json stays as it was (here: absent).
    $impactFolder = Join-Path $Tmp "dash-$id-impact"; New-Item -ItemType Directory -Force $impactFolder | Out-Null
    $impactModule = Join-Path $impactFolder 'DashCheck.oml'; Copy-Item -LiteralPath $module $impactModule
    $built = Api 'impact/map' @{ path = $impactModule }
    Require ($built.code -eq 0 -and $built.fresh -eq $true -and $built.project -eq "dash-$id-impact".ToLowerInvariant() -and $built.cli -like 'oml map build * --in *') "impact/map first build: $($built | ConvertTo-Json -Depth 4 -Compress)"
    $again = Api 'impact/map' @{ path = $impactModule }
    Require ($again.code -eq 0 -and $again.fresh -eq $false -and $again.project -eq $built.project -and $again.cli -notmatch '--in') "impact/map again: $($again | ConvertTo-Json -Depth 4 -Compress)"
    Require (-not (Test-Path -LiteralPath (Join-Path $startProject '.oml\map.json'))) 'impact/map left a map.json in the start project'
    $traced = Api 'map/impact' @{ project = $built.project; elements = @('DashCheck.PvCard') }
    Require ($traced.code -eq 0 -and $traced.view -and $null -ne $traced.report -and $traced.report.title) "map/impact: $($traced | ConvertTo-Json -Depth 3 -Compress)"
    Write-Host 'ok   dashboard: impact builds its map (new, then incremental), keeps the folder''s map.json, and returns the report as data'

    # Check a module: oml check <module.oml>, read only. Only the path is taken: any other field, a file that is not
    # .oml, or an option-like path is refused, and the report options of oml check are never reachable.
    $checked = Api 'module/check' @{ path = $module }
    Require ($checked.code -in 0, 1 -and $null -ne $checked.output.summary -and $checked.cli -eq "oml check $module" -and $checked.module -eq [IO.Path]::GetFileNameWithoutExtension($module)) "module/check: $($checked | ConvertTo-Json -Depth 3 -Compress)"
    $checkBefore = @(Get-ChildItem -LiteralPath (Split-Path $module) -File).Count
    foreach ($bad in @(@{ path = $module; out = (Join-Path $Tmp 'c.html') }, @{ path = $module; json = (Join-Path $Tmp 'c.json') }, @{ path = $module; rules = 'x.json' },
        @{ path = $module; initRules = $true }, @{ path = $module; args = @('--init-rules') }, @{ path = $module; team = 'Commerce' }, @{ path = '--init-rules' },
        @{ path = (Join-Path $Tmp 'missing.oml') }, @{ path = $usageLog }, @{})) {
        try { Api 'module/check' $bad | Out-Null; throw "module/check accepted $($bad | ConvertTo-Json -Compress)" }
        catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "module/check must refuse $($bad | ConvertTo-Json -Compress): $_" }
    }
    Require (-not (Test-Path (Join-Path $Tmp 'c.html')) -and -not (Test-Path (Join-Path $Tmp 'c.json')) -and @(Get-ChildItem -LiteralPath (Split-Path $module) -File).Count -eq $checkBefore) 'module/check wrote a file'
    try { Invoke-WebRequest "$base/api/module/check" -Headers $headers -UseBasicParsing | Out-Null; throw 'GET module/check answered' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 404) "GET module/check must be 404: $_" }
    Write-Host 'ok   dashboard: Check action (oml check of one module, read only; every other field refused)'

    # Bad input is refused with a clear message, not run.
    try { Api 'inspect' @{ path = '--help' } | Out-Null; throw 'option-like path accepted' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "option-like path: $_" }
    try { Api 'describe' @{ path = $module; name = 'a b; rm' } | Out-Null; throw 'bad name accepted' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "bad name: $_" }

    # Uploads: a font and an image, converted and returned; the temporary folder is gone afterwards.
    $font = Get-ChildItem "$env:WINDIR\Fonts" -Filter *.ttf | Sort-Object Length | Select-Object -First 1
    Require $font 'No Windows font to convert'
    $fonts = Api 'convert/fonts' @{ files = @(@{ name = $font.Name; data = [Convert]::ToBase64String([IO.File]::ReadAllBytes($font.FullName)) }) }
    Require ($fonts.code -eq 0 -and $fonts.files[0].output -like '*.woff2' -and $fonts.files[0].outputBytes -gt 0) "font conversion: $($fonts | ConvertTo-Json -Depth 4 -Compress)"
    $woff2 = [Convert]::FromBase64String($fonts.files[0].data)
    Require ([Text.Encoding]::ASCII.GetString($woff2, 0, 4) -eq 'wOF2') 'font result is not WOFF2'
    Add-Type -AssemblyName System.Drawing
    $bitmap = [Drawing.Bitmap]::new(640, 320)
    $graphics = [Drawing.Graphics]::FromImage($bitmap); $graphics.Clear([Drawing.Color]::FromArgb(200, 60, 40)); $graphics.FillEllipse([Drawing.Brushes]::White, 40, 40, 240, 240); $graphics.Dispose()
    $png = Join-Path $Tmp "dash-$id.png"; $bitmap.Save($png, [Drawing.Imaging.ImageFormat]::Png); $bitmap.Dispose()
    $images = Api 'convert/images' @{ to = 'webp'; maxWidth = 320; quality = 80; files = @(
        @{ name = 'a.png'; data = [Convert]::ToBase64String([IO.File]::ReadAllBytes($png)) },
        @{ name = 'b.png'; data = [Convert]::ToBase64String([IO.File]::ReadAllBytes($png)) }) }
    Require ($images.code -eq 0 -and @($images.files).Count -eq 2 -and $images.files[0].output -eq 'a.optimized.webp' -and $images.files[0].after.width -eq 320 -and $images.zipDownload -and !$images.zip) "image conversion: $($images | ConvertTo-Json -Depth 4 -Compress)"
    Require (@(Get-ChildItem $dashTemp -Directory -Filter 'oml-dashboard-*' -ErrorAction SilentlyContinue).Count -eq 0) 'Upload folders were not deleted'
    $pngData = [Convert]::ToBase64String([IO.File]::ReadAllBytes($png))
    $ico = Api 'convert/images' @{ to = 'ico'; files = @(@{ name = 'logo.png'; data = $pngData }) }
    $icoBytes = if ($ico.files[0].data) { [Convert]::FromBase64String($ico.files[0].data) } else { [byte[]]@() }
    Require ($ico.code -eq 0 -and $ico.files[0].output -like '*.ico' -and $ico.files[0].outputFormat -eq 'ico' -and $icoBytes.Length -gt 6 -and
        $icoBytes[0] -eq 0 -and $icoBytes[1] -eq 0 -and $icoBytes[2] -eq 1 -and $icoBytes[3] -eq 0 -and $icoBytes[4] -eq 3) "ICO conversion must return a 3-size .ico: $($ico | ConvertTo-Json -Depth 4 -Compress)"
    try { Api 'convert/images' @{ files = @(@{ name = 'fav.ico'; data = $ico.files[0].data }) } | Out-Null; throw 'ICO input without a format accepted' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400 -and $_.ErrorDetails.Message -match 'need a target format') "ICO input with Same as input must ask for a format: $_" }
    try { Api 'convert/images' @{ to = 'bmp'; files = @(@{ name = 'logo.png'; data = $pngData }) } | Out-Null; throw 'unknown image format accepted' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "unknown image format must be refused: $_" }
    Require ($images.cli -eq 'oml image batch <folder with these files> --to webp --max-width 320 --quality 80 --out <output folder>') "batch CLI line: $($images.cli)"

    # The image form's options reach the CLI, and details come back.
    $ico2 = Api 'convert/images' @{ to = 'ico'; sizes = @(32, 16); files = @(@{ name = 'logo.png'; data = $pngData }) }
    $ico2Bytes = [Convert]::FromBase64String($ico2.files[0].data)
    Require ($ico2.code -eq 0 -and $ico2Bytes[4] -eq 2 -and (@($ico2.files[0].details.sizes) -join ',') -eq '16,32' -and $ico2.cli -eq 'oml image logo.png --to ico --sizes 16,32') "ICO --sizes: $($ico2 | ConvertTo-Json -Depth 4 -Compress)"
    $trace = Api 'convert/images' @{ to = 'svg'; colors = 2; tolerance = 0.5; minArea = 4; alphaThreshold = 128; transparentBg = $true; precision = 2; files = @(@{ name = 'logo.png'; data = $pngData }) }
    Require ($trace.code -eq 0 -and $trace.files[0].outputFormat -eq 'svg' -and $trace.files[0].details.mode -eq 'trace' -and $trace.files[0].details.removedBackground -and
        $trace.cli -eq 'oml image logo.png --to svg --colors 2 --tolerance 0.5 --min-area 4 --alpha-threshold 128 --transparent-bg --precision 2') "trace options: $($trace.files[0].details | ConvertTo-Json -Compress) $($trace.cli)"
    $embed = Api 'convert/images' @{ to = 'svg'; mode = 'embed'; files = @(@{ name = 'logo.png'; data = $pngData }) }
    Require ($embed.code -eq 0 -and $embed.files[0].details.mode -eq 'embed') 'embed mode'
    $svgIn = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><title>t</title><g id="unused"><rect x="2" y="2" width="20" height="20" fill="#ff0000"/></g></svg>'))
    $optimized = Api 'convert/images' @{ to = 'svg'; precision = 2; removeIds = $true; aggressive = $true; stripTitle = $true; files = @(@{ name = 'icon.svg'; data = $svgIn }) }
    $optimizedText = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($optimized.files[0].data))
    Require ($optimized.code -eq 0 -and $optimizedText -notmatch '<title>' -and $optimizedText -notmatch 'unused' -and $null -ne $optimized.files[0].details.decimals) "SVG optimizer options: $optimizedText"
    # One file: only the options for its type are used and shown, and the shown command runs as it is.
    function Run-Shown([string]$Cli, [string]$Path) {
        $words = ($Cli -replace '^oml image ', '') -split ' '
        $words[0] = $Path
        & $Oml image @words --out "$Path.shown.svg" --force | Out-Null
        return $LASTEXITCODE
    }
    $svgFile = Join-Path $Tmp "dash-$id-icon.svg"; [IO.File]::WriteAllBytes($svgFile, [Convert]::FromBase64String($svgIn))
    $svgOnly = Api 'convert/images' @{ to = 'svg'; colors = 3; transparentBg = $true; precision = 2; aggressive = $true; files = @(@{ name = 'icon.svg'; data = $svgIn }) }
    Require ($svgOnly.code -eq 0 -and $svgOnly.cli -eq 'oml image icon.svg --to svg --precision 2 --aggressive' -and $null -eq $svgOnly.files[0].details.note) "SVG file with tracing options: $($svgOnly.cli) $($svgOnly.files[0].details | ConvertTo-Json -Compress)"
    Require ((Run-Shown $svgOnly.cli $svgFile) -eq 0) "the shown command fails: $($svgOnly.cli)"
    $pngOnly = Api 'convert/images' @{ to = 'svg'; colors = 2; precision = 2; aggressive = $true; removeIds = $true; stripTitle = $true; files = @(@{ name = 'logo.png'; data = $pngData }) }
    Require ($pngOnly.code -eq 0 -and $pngOnly.cli -eq 'oml image logo.png --to svg --colors 2 --precision 2') "PNG file with SVG-only options: $($pngOnly.cli)"
    Require ((Run-Shown $pngOnly.cli $png) -eq 0) "the shown command fails: $($pngOnly.cli)"
    try { Api 'convert/images' @{ to = 'svg'; colors = 99; files = @(@{ name = 'logo.png'; data = $pngData }) } | Out-Null; throw 'colors 99 accepted' }
    catch { Require ($_.ErrorDetails.Message -match 'Colours \(--colors\) must be a whole number from 1 to 32') "error names the field and the option: $($_.ErrorDetails.Message)" }
    $tall = Api 'convert/images' @{ to = 'png'; maxHeight = 100; files = @(@{ name = 'logo.png'; data = $pngData }) }
    Require ($tall.code -eq 0 -and $tall.files[0].after.height -eq 100) "max height: $($tall.files[0] | ConvertTo-Json -Compress)"
    # Each wrong value is refused before anything runs.
    foreach ($bad in @(@{ to = 'svg'; colors = 99 }, @{ to = 'svg'; tolerance = 'smooth' }, @{ to = 'ico'; sizes = @(300) }, @{ to = 'ico'; sizes = @(16, 16) },
        @{ to = 'ico'; maxWidth = 64 }, @{ to = 'png'; quality = 80 }, @{ to = 'svg'; mode = 'embed'; colors = 3 }, @{ to = 'png'; sizes = @(16) },
        @{ to = 'webp'; aggressive = $true }, @{ to = 'svg'; mode = 'vector' }, @{ to = 'svg'; mode = 5 }, @{ to = 'webp'; maxHeight = 0 }, @{ to = 'svg'; removeIds = 'yes' })) {
        $bad.files = @(@{ name = 'logo.png'; data = $pngData })
        try { Api 'convert/images' $bad | Out-Null; throw "image options accepted: $($bad | ConvertTo-Json -Compress)" }
        catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "image options must be refused: $($bad.Keys -join ',') $_" }
    }

    # Architecture from dropped files: an honest CLI line, and the report follows the dashboard theme (#theme=).
    $arch = Api 'architecture' @{ files = @(@{ name = 'DashCheck.oml'; data = [Convert]::ToBase64String([IO.File]::ReadAllBytes($module)) }) }
    try {
        # The JSON is always written (it names the applications for the page's switches); its download only when asked.
        Require ($arch.view -and $arch.cli -eq 'oml architecture --in <folder with these files> --out architecture.html --json architecture.json' -and -not $arch.jsonDownload -and
            $null -ne $arch.PSObject.Properties['applications']) "architecture upload: code $($arch.code), $($arch.cli), applications $(@($arch.applications) -join ',')"
        Require ((Invoke-WebRequest "$base/view/$($arch.view)" -UseBasicParsing).Content -match 'hashTheme\(\)') 'the architecture page must read #theme='
    } finally { if ($arch.path) { Remove-Item (Split-Path $arch.path) -Recurse -Force -ErrorAction SilentlyContinue } }
    foreach ($template in 'Checks\architecture', 'Checks\check', 'Reviews\review') {
        Require ((Get-Content (Join-Path $PSScriptRoot "..\src\Core\$template-template.html") -Raw) -match "theme\(hashTheme\(\)\|\|") "$template template must read #theme= first"
    }

    # The front end is split into modules under web/ (core, pages, data). Every file is served; the safety patterns
    # are checked across all of them.
    $web = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\Dashboard\web'))
    $allJs = @(Get-ChildItem $web -Recurse -Filter *.js | ForEach-Object { Get-Content $_ -Raw }) -join "`n"
    Require ($allJs -notmatch "'C:\\[A-Za-z]") 'web: a path in a JavaScript string needs \\ (one backslash disappears)'
    # oml studio changes and api exit 1 when a part is under problems (shown as warnings): every call accepts [0, 1] (the change
    # feed used to accept 0 only and showed an error instead of the changes).
    $studioCalls = @([regex]::Matches($allJs, "need\(await api\('studio/(changes|api)'[^\r\n]*") | ForEach-Object Value)
    Require ($studioCalls.Count -ge 2 -and @($studioCalls | Where-Object { $_ -notmatch '\}\), \[0, 1\]\)' }).Count -eq 0) "web: studio/changes and studio/api calls must accept exit 1: $($studioCalls -join ' | ')"
    # The What changed page: a part oml studio api left out (not answered, under problems) is said so, never "uses no other
    # application's elements" (it read a missing consumes as none); consumedBy (who uses it) and consumes (what it uses, by
    # producer) are both shown; the last report shows a partial change feed (summary.feedPartial
    # and feed.problems, which report.md shows), where the copies are (files.previous) and next.
    $watchJs = Get-Content (Join-Path $web 'pages\watch.js') -Raw
    Require ($watchJs -match "o\.consumes === undefined \? \[notAnswered\('Uses'\)\]" -and $watchJs -match "o\.consumedBy === undefined \? \[notAnswered\('Used by'\)\]" -and $watchJs -match 'c\.producer \|\|' -and $watchJs -match 'o\.urlNote \|\|' -and $watchJs -match "o\.exposes === undefined \? notAnswered\('Exposes'\)" -and $watchJs -match 'not answered \(see below\)') 'web: watch.js must show an api part that was not answered as not answered'
    # The api map showed neither notes (descriptions none, kinds not known: the Description column was blank with no word)
    # nor consumesSource (which applications Uses was read from); the JSON and terminal views did.
    Require ($watchJs -match 'o\.consumesSource \? h\(''p'', \{ class: ''muted small'', text: `Uses: \$\{o\.consumesSource\}`' -and $watchJs -match '\(o\.notes \|\| \[\]\)\.map\(n => h\(''p''')'web: watch.js must show the api answer''s notes and consumesSource'
    Require ($watchJs -match 's\.feedPartial\) badges\.push' -and $watchJs -match 'r\.feed\.problems \|\| \[\]\)\.map' -and $watchJs -match 'r\.files && r\.files\.previous' -and $watchJs -match 'if \(r\.next\)') 'web: watch.js must show a partial change feed, its problems, files.previous and next of the last report'
    # Show what changed takes the application (--app, picked from the list oml studio gives) and where the change feed
    # starts (--since, a date that defaults to the last look): it sent only the folder once, so a run pulled every
    # application of the environment. And the last report shows what a run did not compare (notRead, partsNotRead).
    Require ($watchJs -match "if \(appInput\.value\) body\.app = appInput\.value" -and $watchJs -match "if \(sinceInput\.value && sinceInput\.value !== lastLook\) body\.since = sinceInput\.value" -and
        $watchJs -match "h\('select', \{ id: 'watch-run-app' \}" -and $watchJs -match "type: 'date', id: 'watch-run-since'" -and $watchJs -match "api\('studio/apps'\)") 'web: What changed must offer the application list and the feed start'
    Require ($watchJs -match 's\.notRead\) badges\.push' -and $watchJs -match 's\.partsNotRead\) badges\.push' -and $watchJs -match "c\.notRead \? h\('span'") 'web: watch.js must show modules not read and parts not compared'
    # The feed's changes with no known application (their module is no longer listed) and those another --app left out are said, never dropped in silence.
    Require ($watchJs -match '\[r\.feed\.applicationNote, r\.feed\.applicationsNote\]\.filter\(Boolean\)' -and $watchJs -match 'o\.applicationNote \? h\(') 'web: watch.js must show the change feed''s applicationNote and applicationsNote'
    Require ($allJs -notmatch 'document\.add\(' -and ([regex]::Matches($allJs, 'document\.body\.append\(').Count -ge 2)) 'web: download() and the copy fallback must use document.body.append'
    Require ($allJs -match "window\.addEventListener\('dragover', e => \{ if \(hasFiles\(e\)\) e\.preventDefault\(\); \}\)" -and
        $allJs -match "window\.addEventListener\('drop', e => \{" -and $allJs -match '\.dropGuard\(\)') 'web: the page-wide drop guard is missing'
    # Every file under web/ is served (root files and one folder level).
    foreach ($webFile in @(Get-ChildItem $web -Recurse -File)) {
        $rel = $webFile.FullName.Substring($web.Length + 1).Replace('\', '/')
        $r = Invoke-WebRequest "$base/$rel" -UseBasicParsing
        Require ($r.StatusCode -eq 200 -and $r.Headers['Content-Type']) "web file not served: $rel"
    }
    # Traversal attempts are refused before any normalization: .., deeper paths, backslashes.
    Require ((Raw $port '/x/../app.css' @{ Host = $hostHeader }) -eq 404) 'web: /x/../app.css must be 404'
    Require ((Raw $port '/a/b/c.js' @{ Host = $hostHeader }) -eq 404) 'web: /a/b/c.js must be 404'
    Require ((Raw $port '/core\dom.js' @{ Host = $hostHeader }) -eq 404) 'web: a backslash path must be 404'

    # The cookbook lists every command of oml help --all (a sub-command such as "spec check" counts on its own).
    $dataJs = Get-Content (Join-Path $web 'data\cookbook.js') -Raw
    $commands = foreach ($line in (& $Oml help --all) -match '^oml ') {
        $words = $line -split '\s+'
        if ($words[2] -match '^[a-z][a-z0-9-]*(\|[a-z][a-z0-9-]*)+$') { $words[2] -split '\|' | ForEach-Object { "$($words[1]) $_" } }
        elseif ($words[2] -match '^[a-z][a-z0-9-]*$') { "$($words[1]) $($words[2])" }
        else { $words[1] }
    }
    # A merged command's new form may still be in the cookbook under its old name (the cookbook moves to the new forms later).
    $oldName = @{ 'doc library' = 'outsystems-docs'; 'doc warning' = 'explain-warning'; 'spec model-types' = 'model-types'; 'spec widget-types' = 'widget-types'
                  'spec expr' = 'expression'; 'learn usage' = 'log summary'; 'menu explorer' = 'explorer-menu'; 'map mock' = 'mock' }
    $missing = @($commands | Sort-Object -Unique | Where-Object { $dataJs -notmatch ("'oml " + [regex]::Escape($_) + "[ ']") -and -not ($oldName.ContainsKey($_) -and $dataJs -match ("'oml " + [regex]::Escape($oldName[$_]) + "[ ']")) })
    Require (@($commands).Count -ge 40 -and $missing.Count -eq 0) "Cookbook (web/data/cookbook.js) misses: $($missing -join '; ')"
    # Every cookbook line is a command this oml has: with --help it prints the usage (exit 0, nothing run, nothing written
    # in an empty folder; placeholders do not matter), and each of its options is in that usage, so a row for an option
    # this release lacks (apply --studio, check --flat) fails here. "> file" ends a line.
    $helpDir = Join-Path $Tmp "dash-$id-cookbook-help"; New-Item -ItemType Directory -Force $helpDir | Out-Null
    $globalOptions = @('--json', '--human', '--pretty', '--timings', '--ask', '--no-profile', '--help', '--select')
    $cookLines = foreach ($m in [regex]::Matches($dataJs, "(?m)^\s*\['((?:[^'\\]|\\.)*)'")) {
        $text = [regex]::Replace($m.Groups[1].Value, '\\(.)', '$1')
        $words = @(foreach ($t in [regex]::Matches($text, '"([^"]*)"|(\S+)')) { if ($t.Groups[1].Success) { $t.Groups[1].Value } else { $t.Groups[2].Value } })
        $end = [Array]::IndexOf($words, '>'); if ($end -gt 0) { $words = $words[0..($end - 1)] }
        if ($words[0] -eq 'oml' -and $words.Count -gt 1) { , @($words[1..($words.Count - 1)]) }
    }
    $cookAnswers = $cookLines | ForEach-Object -ThrottleLimit 8 -Parallel {
        Set-Location $using:helpDir
        $text = (& $using:Oml @_ --help 2>&1 | Out-String)
        [pscustomobject]@{ Line = $_ -join ' '; Words = $_; Code = $LASTEXITCODE; Text = $text }
    }
    # An option may be in the command's other usage lines ("oml image batch <folder> [same options]"): its whole help too.
    $wholeHelp = @{}
    Push-Location $helpDir
    try { foreach ($w in @($cookLines | ForEach-Object { $_[0] } | Sort-Object -Unique)) { $wholeHelp[$w] = (& $Oml $w --help 2>&1 | Out-String) } }
    finally { Pop-Location }
    # Accepted by the command but missing from its usage line (src/Shared/CliUsage.cs): add it there, then drop it here.
    # inspect --out is the generic --out (any command that prints JSON and has none of its own; see oml help --all).
    $usageGaps = @{ 'test' = @('--file'); 'inspect' = @('--out') }
    $cookWrong = @(foreach ($a in $cookAnswers) {
        $known = $a.Text + $wholeHelp[$a.Words[0]]
        $unknown = @($a.Words | Where-Object { $_ -match '^--[a-z][a-z0-9-]*$' -and $_ -notin $globalOptions -and $_ -notin $usageGaps[$a.Words[0]] -and $known -notmatch ([regex]::Escape($_) + '(?![a-z0-9-])') })
        if ($a.Code -ne 0 -or $a.Text -match 'Unknown (option|command)|Unhandled exception' -or $unknown.Count -gt 0) { "oml $($a.Line): exit $($a.Code)$(if ($unknown) { ", not in its usage: $($unknown -join ', ')" })" }
    })
    $cookLeft = @(Get-ChildItem $helpDir -Force -Recurse | Where-Object { $_.Name -ne '.oml' -and $_.FullName -notmatch '\\\.oml(\\|$)' })
    Require (@($cookAnswers).Count -ge 150 -and $cookWrong.Count -eq 0 -and $cookLeft.Count -eq 0) "Cookbook lines with --help ($(@($cookAnswers).Count)): $($cookWrong -join '; ')$(if ($cookLeft) { "; a line wrote $($cookLeft.FullName -join ', ')" })"
    Write-Host "ok   dashboard: $(@($cookAnswers).Count) cookbook lines print their usage with --help, every option of each in it"
    try { Api 'convert/images' @{ files = @(@{ name = '..\evil.png'; data = 'AAAA' }) } | Out-Null; throw 'path in upload name accepted' }
    catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "path in upload name: $_" }

    # Downloads: /download/<id> needs the key (in the query, a link sends no header), and an id expires.
    $zipPath = "/download/$($images.zipDownload)"
    $zip = Invoke-WebRequest "$base$($zipPath)?key=$key" -UseBasicParsing
    Require ($zip.StatusCode -eq 200 -and $zip.Content[0] -eq 0x50 -and $zip.Content[1] -eq 0x4B -and $zip.Headers['Content-Security-Policy'] -eq 'sandbox' -and $zip.Headers['Content-Disposition'] -match 'attachment; filename="images-optimized.zip"') 'zip download'
    Require ((Raw $port $zipPath @{ Host = $hostHeader }) -eq 403) 'download without key must be 403'
    Require ((Raw $port "$($zipPath)?key=wrong" @{ Host = $hostHeader }) -eq 403) 'download with a wrong key must be 403'
    Require ((Raw $port "$($zipPath)?key=$key" @{ Host = "evil.example:$port" }) -eq 403) 'download with a wrong Host must be 403'
    Require ((Raw $port "/download/00000000000000000000000000000000?key=$key" @{ Host = $hostHeader }) -eq 404) 'unknown download id must be 404'
    $expiresAt = [DateTime]::UtcNow.AddSeconds($downloadSeconds)

    # Get modules: a folder with an .oml and an .oap, the package's modules, extraction, and an upload.
    $folder = Join-Path $Tmp "dash-$id-folder"
    New-Item -ItemType Directory -Force (Join-Path $folder 'sub') | Out-Null
    Copy-Item $module (Join-Path $folder 'sub\DashCheck.oml')
    $oap = Join-Path $folder 'DashApp.oap'
    $packed = & $Oml app pack $oap --name DashApp $module | ConvertFrom-Json
    Require ($LASTEXITCODE -eq 0 -and $packed.saved) 'app pack for the folder test'
    $listing = Api 'modules/folder' @{ folder = $folder }
    Require (@($listing.files).Count -eq 2 -and ($listing.files | Where-Object kind -eq 'oml').path -eq (Join-Path $folder 'sub\DashCheck.oml') -and ($listing.files | Where-Object kind -eq 'oap').name -eq 'DashApp.oap' -and $listing.cli -like 'Get-ChildItem *') "folder listing: $($listing | ConvertTo-Json -Depth 4 -Compress)"
    $package = Api 'modules/app' @{ path = $oap }
    Require ($package.code -eq 0 -and $package.output.modules[0].name -eq 'DashCheck' -and $package.output.applications[0].name -eq 'DashApp' -and $package.cli -like 'oml app list *') "package listing: $($package | ConvertTo-Json -Depth 5 -Compress)"
    $extracted = Api 'modules/extract' @{ path = $oap }
    Require ($extracted.code -eq 0 -and (Test-Path -LiteralPath $extracted.output.extracted[0].path) -and $extracted.output.extracted[0].path.StartsWith($first.workFolder, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $oap)) "package extraction: $($extracted | ConvertTo-Json -Depth 5 -Compress)"
    $uploaded = Api 'modules/upload' @{ files = @(@{ name = 'Up.oml'; data = [Convert]::ToBase64String([IO.File]::ReadAllBytes($module)) }) }
    Require ((Test-Path -LiteralPath $uploaded.files[0].path) -and $uploaded.files[0].kind -eq 'oml' -and $uploaded.folder.StartsWith($first.workFolder, [StringComparison]::OrdinalIgnoreCase)) 'module upload kept in the work folder'
    foreach ($bad in @(@('modules/folder', @{ folder = (Join-Path $Tmp 'no-such-folder') }), @('modules/app', @{ path = $module }), @('modules/upload', @{ files = @(@{ name = 'x.txt'; data = 'AAAA' }) }),
        @('convert/images', @{ files = @(@{ name = 'notes.png'; data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('just text')) }) }),
        @('convert/fonts', @{ files = @(@{ name = 'empty.woff'; data = '' }) }), @('architecture', @{ in = @($folder); layers = (Join-Path $Tmp 'missing-layers.json') }))) {
        try { Api $bad[0] $bad[1] | Out-Null; throw "$($bad[0]) accepted bad input" }
        catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "$($bad[0]) bad input must be 400: $_" }
    }
    # Architecture: --json, and both files through /download.
    $arch = Api 'architecture' @{ in = @($folder); json = $true }
    Require ($arch.code -eq 0 -and $arch.view -and $arch.download -and $arch.jsonDownload -and !$arch.html -and $arch.cli -match '--json') "architecture report: $($arch | ConvertTo-Json -Depth 3 -Compress)"
    $archJson = Invoke-RestMethod "$base/download/$($arch.jsonDownload)?key=$key"
    Require ($archJson.schema -eq 1) 'architecture JSON download'
    # Extension inspect.
    $xif = Join-Path $folder 'DashExt.xif'
    $null = & $Oml extension new $xif --name DashExt
    $ext = Api 'extension/inspect' @{ path = $xif }
    Require ($ext.code -eq 0 -and $ext.output.name -eq 'DashExt' -and $ext.cli -like 'oml extension inspect *') 'extension inspect'
    Remove-Item -LiteralPath $folder, (Split-Path $extracted.folder), $uploaded.folder -Recurse -Force
    # The zip id has expired by now (--download-seconds).
    while ([DateTime]::UtcNow -lt $expiresAt.AddSeconds(1)) { Start-Sleep -Milliseconds 250 }
    Require ((Raw $port "$($zipPath)?key=$key" @{ Host = $hostHeader }) -eq 404) 'an expired download must be 404'
    Write-Host 'ok   dashboard: module sources (folder, package, upload), /download key and expiry, architecture --json, extension inspect'

    # No write endpoint exists, not even a hidden one.
    foreach ($path in 'install', 'publish', 'references', 'apply', 'run', 'openapi', 'check', 'check/init-rules', 'test/scaffold', 'translations/export', 'approve', 'code/approve', 'code/run') {
        foreach ($method in 'GET', 'POST') {
            try { Invoke-WebRequest "$base/api/$path" -Method $method -Headers $headers -UseBasicParsing | Out-Null; throw "$method $path answered" }
            catch { Require ($_.Exception.Response.StatusCode.value__ -eq 404) "$method /api/$path must be 404: $_" }
        }
    }
    Write-Host 'ok   dashboard: 127.0.0.1 only, key/Host/Origin checks, doctor, inspect, describe, find, schema, uploads, no write endpoints'

    function Refused([string]$Path, $Body, [string]$What) {
        try { Api $Path $Body | Out-Null; throw "$What accepted" }
        catch { Require ($_.Exception.Response.StatusCode.value__ -eq 400) "$What must be refused with 400: $_" }
    }

    # Review: risks, changes, findings, Markdown and release notes.
    $review = Api 'review' @{ before = $blank; after = $module }
    Require ($review.code -eq 0 -and $review.output.summary.added -ge 4 -and $review.markdown -match 'Logic bugs are not covered' -and $review.notes -and $review.view -and $review.download -and $review.markdownDownload -and $review.cli -like 'oml review *--md *--notes *') "review endpoint: $($review | ConvertTo-Json -Depth 8 -Compress)"
    # The large outputs come from /download/<id>, not inside the JSON answer.
    Require ((Invoke-WebRequest "$base/download/$($review.download)?key=$key" -UseBasicParsing).Content -match '<html') 'review HTML download'
    Require ([Text.Encoding]::UTF8.GetString((Invoke-WebRequest "$base/download/$($review.markdownDownload)?key=$key" -UseBasicParsing).RawContentStream.ToArray()) -match 'Logic bugs are not covered') 'review Markdown download'
    Refused 'review' @{ before = $module; after = $module } 'review of a file with itself'

    # Dif (oml show-change): a walkthrough Markdown file is read as it is; only an existing .md of at most 2 MB.
    $difFile = Join-Path $Tmp "dash-$id-walkthrough.md"
    Set-Content $difFile -Encoding utf8 ("# Walkthrough`n`nThe card block [[" + (Split-Path $module -Leaf) + "#PvCard]] is new; this sentence is long enough to comment on.`n`n" +
        "``````callstack`n Render() [[" + (Split-Path $module -Leaf) + "#PvCard]]`n+" + [char]0x2514 + "-- ShowCard(item)   # new`n```````n`n" +
        "``````review`nbefore: " + (Split-Path $blank -Leaf) + "`nafter: " + (Split-Path $module -Leaf) + "`n```````n`n" +
        "``````flow diff`nbefore: " + (Split-Path $blank -Leaf) + "`nafter: " + (Split-Path $module -Leaf) + "`naction: PvCard/RenderCard`n```````n" +
        "Today and proposed, as images:`n`n:::gallery side-by-side`n![Today](media/save-today.png)`n![Proposed](media/save-proposed.png)`n:::`n`n" +
        "A single image: ![Same](./media/save-today.png)`n`n![Gone](media/missing.png)`n")
    # Two tiny valid PNGs next to the walkthrough, a file outside its folder and a junction that leads there.
    $png1 = [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==')
    $mediaFolder = Join-Path $Tmp 'media'
    New-Item -ItemType Directory -Force $mediaFolder | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $mediaFolder 'save-today.png'), $png1)
    [IO.File]::WriteAllBytes((Join-Path $mediaFolder 'save-proposed.png'), $png1)
    Set-Content (Join-Path $mediaFolder 'notes.txt') 'not media'
    Set-Content (Join-Path $mediaFolder 'evil.svg') '<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>'
    $outside = Join-Path $Tmp "dash-$id-outside"; New-Item -ItemType Directory -Force $outside | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $outside 'secret.png'), $png1)
    # A leftover link from an interrupted run is removed as a link first (never by recursing into its target).
    Remove-TestFolder (Join-Path $mediaFolder 'jump')
    New-Item -ItemType Junction -Path (Join-Path $mediaFolder 'jump') -Target $outside | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $Tmp 'above.png'), $png1)
    $dif = Api 'dif'
    Require ($null -eq $dif.file -and $dif.hint -match 'oml dashboard --change') "dif without a file: $($dif | ConvertTo-Json -Compress)"
    $dif = Api 'dif' @{ path = $difFile }
    Require ($dif.file -eq $difFile -and $dif.folder -eq (Split-Path $difFile) -and $dif.markdown -match 'callstack' -and $dif.modified) "dif endpoint: $($dif | ConvertTo-Json -Compress)"
    Refused 'dif' @{ path = $module } 'dif of a file that is not Markdown'
    Refused 'dif' @{ path = (Join-Path $Tmp 'missing.md') } 'dif of a missing file'
    Refused 'dif' @{} 'dif without a path'
    # oml flow (the flow fences): nodes with positions, connectors; a block answers with the flows it holds, no nodes.
    $flow = Api 'flow' @{ path = $module; name = 'PvCard/RenderCard' }
    Require ($flow.code -eq 0 -and $flow.output.element -like '*PvCard/RenderCard' -and @($flow.output.nodes).Count -ge 2 -and @($flow.output.edges).Count -ge 1 -and $null -ne $flow.output.nodes[0].x -and $flow.cli -like 'oml flow *') "flow endpoint: $($flow | ConvertTo-Json -Depth 6 -Compress)"
    $noFlow = Api 'flow' @{ path = $module; name = 'PvCard' }
    Require ($noFlow.code -eq 0 -and -not $noFlow.output.nodes -and @($noFlow.output.flows | Where-Object path -like '*PvCard/RenderCard').Count -eq 1 -and $noFlow.output.next -like 'oml flow *') "flow of a block: $($noFlow | ConvertTo-Json -Depth 6 -Compress)"
    $cliFlow = & $Oml flow $module 'PvCard/RenderCard' | ConvertFrom-Json
    Require ($LASTEXITCODE -eq 0 -and @($cliFlow.nodes | Where-Object kind -eq 'Start').Count -eq 1) "oml flow: $($cliFlow | ConvertTo-Json -Depth 6 -Compress)"
    # Every run lists the nodes and edges in the same order (the model's child order changes from one load to the next).
    # (Run from the test's own folder: no project of its own, so cold by the run config.)
    $runs = 1..3 | ForEach-Object { (& $Oml flow $module 'PvCard/RenderCard' | Out-String).Trim() }
    Require (@($runs | Select-Object -Unique).Count -eq 1) "oml flow: the order changes between runs: $($runs -join ' | ')"
    # /dif-media serves a media file below the walkthrough's folder, with the key in the query, and nothing else.
    function Media([string]$Rel, [string]$Md = $difFile, [string]$K = $key) {
        Invoke-WebRequest ("$base/dif-media?key=" + [uri]::EscapeDataString($K) + '&md=' + [uri]::EscapeDataString($Md) + '&path=' + [uri]::EscapeDataString($Rel)) -UseBasicParsing -SkipHttpErrorCheck
    }
    $ok = Media 'media/save-today.png'
    Require ($ok.StatusCode -eq 200 -and $ok.Headers['Content-Type'] -eq 'image/png' -and $ok.Content[1] -eq 0x50 -and $ok.Headers['Content-Security-Policy'] -match 'sandbox') "dif-media png: $($ok.StatusCode) $($ok.Headers['Content-Type'])"
    Require ((Media './media/save-today.png').StatusCode -eq 200 -and (Media 'media\save-today.png').StatusCode -eq 200) 'dif-media: ./ and backslash paths'
    $svg = Media 'media/evil.svg'
    Require ($svg.StatusCode -eq 200 -and $svg.Headers['Content-Type'] -eq 'image/svg+xml' -and $svg.Headers['Content-Security-Policy'] -match "default-src 'none'" -and $svg.Headers['Content-Security-Policy'] -match 'sandbox') 'dif-media svg must carry a sandbox CSP'
    Require ((Media 'media/save-today.png' $difFile 'wrong').StatusCode -eq 403) 'dif-media with a wrong key must be 403'
    Require ((Raw $port '/dif-media?path=media%2Fsave-today.png' @{ Host = $hostHeader }) -eq 403) 'dif-media without a key must be 403'
    foreach ($bad in '../above.png', '..\above.png', 'media/../../above.png', 'media/%2e%2e/above.png', $outside, "$Tmp\above.png", '\\localhost\c$\x.png', '//localhost/x.png', 'C:above.png', 'media/save-today.png:stream', 'media/jump/secret.png') {
        $r = Media $bad
        Require ($r.StatusCode -in 403, 404 -and $r.Headers['Content-Type'] -notmatch 'image') "dif-media must refuse '$bad': $($r.StatusCode)"
    }
    Require ((Media '../above.png').StatusCode -eq 403 -and (Media 'media/jump/secret.png').StatusCode -eq 403) 'dif-media escape must be 403'
    Require ((Media 'media/notes.txt').StatusCode -eq 403) 'dif-media of a non-media extension must be 403'
    Require ((Media 'media/missing.png').StatusCode -eq 404) 'dif-media of a missing file must be 404'
    Require ((Media 'media/save-today.png' $module).StatusCode -eq 404) 'dif-media with an md that is not Markdown must be 404'
    Require ((Media 'media/save-today.png' (Join-Path $Tmp 'missing.md')).StatusCode -eq 404) 'dif-media with a missing md must be 404'
    $unopened = Join-Path $Tmp "dash-$id-other.md"; Set-Content $unopened '# Not opened'
    Require ((Media 'media/save-today.png' $unopened).StatusCode -eq 404) 'dif-media next to a walkthrough the dashboard never opened must be 404'
    Require ((Media '').StatusCode -eq 400) 'dif-media without a path must be 400'
    $range = Invoke-WebRequest ("$base/dif-media?key=$key&md=" + [uri]::EscapeDataString($difFile) + '&path=media%2Fsave-today.png') -Headers @{ Range = 'bytes=0-9' } -UseBasicParsing -SkipHttpErrorCheck
    Require ($range.StatusCode -eq 206 -and $range.Content.Length -eq 10 -and $range.Headers['Content-Range'] -match '^bytes 0-9/') 'dif-media byte range'

    # Search and Docs: doc --search, spec --search, warn, and opening a hit. Only doc, spec, warn, --help and recipes open.
    $search = Api 'search' @{ q = 'confirm popup before delete' }
    Require ($search.code -eq 0 -and @($search.output.hits).Count -ge 1 -and $search.cli -like 'oml doc --search *') 'search endpoint'
    $weak = Api 'search' @{ q = 'zzqx flurb' }
    Require ($weak.code -eq 0 -and @($weak.output.hits).Count -eq 0 -and $weak.output.hint) 'search without a match must give a hint'
    $specSearch = Api 'search' @{ q = 'load detail on click'; scope = 'spec' }
    Require ($specSearch.code -eq 0 -and @($specSearch.output.hits).Count -ge 1 -and @($specSearch.output.hits | Where-Object { $_.kind -notin 'spec', 'key' }).Count -eq 0 -and $specSearch.cli -like 'oml spec --search *') 'spec search endpoint'
    $warn = Api 'search' @{ q = 'NoErrorHandlingInFlow'; scope = 'warn' }
    Require ($warn.code -eq 0 -and $warn.output -match 'NoErrorHandlingInFlow' -and $warn.cli -eq 'oml doc warning NoErrorHandlingInFlow') 'warn endpoint'
    # Every hit of several searches opens (doc, spec, key, warning, recipe and command hits).
    $opens = foreach ($q in 'confirm popup before delete', 'convert png to svg', 'search the docs', 'validation warning cause', 'load detail on click') {
        foreach ($scope in 'all', 'spec') { (Api 'search' @{ q = $q; scope = $scope }).output.hits.open } }
    $opens = @($opens | Sort-Object -Unique)
    Require ($opens.Count -ge 10) "too few search hits to open: $($opens -join ', ')"
    foreach ($open in $opens + @('oml doc warning SQLInjection', 'oml doc rules', 'oml spec entities', 'oml image --help', 'oml doc --help', 'oml spec --help', 'oml doc warning --help', 'skill/recipes/block-popup-event.jsonc')) {
        $opened = Api 'doc/open' @{ open = $open }
        Require ($opened.code -eq 0 -and "$($opened.output)".Length -gt 20) "doc/open $open"
    }
    foreach ($bad in 'oml install a.oml b.oml', 'oml doc --search x', 'skill/recipes/../x.jsonc', 'C:\Windows\win.ini') { Refused 'doc/open' @{ open = $bad } "doc/open '$bad'" }

    # Explorer: find --text, tree, history, describe --css, validate, test bdd.
    $text = Api 'find/text' @{ path = $module; text = 'card'; top = 5 }
    Require ($text.code -eq 0 -and $text.output.hits.name -contains 'PvCard' -and $text.cli -like 'oml find * --text card --top 5') 'find/text endpoint'
    Refused 'find/text' @{ path = $module; text = '--help' } 'find --text with an option as the words'
    $tree = Api 'tree' @{ path = $module; name = 'PvCard'; depth = 1 }
    Require ($tree.code -eq 0 -and $tree.output.path -eq 'PvCard' -and @($tree.output.children).Count -ge 1 -and $tree.cli -like 'oml tree * PvCard --depth 1') 'tree endpoint'
    $sub = Api 'tree' @{ path = $module; name = 'PvCard/PvRoot'; depth = 2 }
    Require ($sub.code -eq 0 -and $sub.output.path -eq 'PvCard/PvRoot') 'tree endpoint with a path'
    Refused 'tree' @{ path = $module; name = 'PvCard; rm' } 'tree with a bad path'
    Refused 'tree' @{ path = $module; name = 'PvCard'; depth = 99 } 'tree with depth 99'
    $history = Api 'inspect' @{ path = $module; history = $true }
    Require ($history.code -eq 0 -and $history.cli -like 'oml inspect *--own --history') 'inspect --history endpoint'
    $dh = Api 'describe' @{ path = $module; name = 'PvCard'; history = $true }
    Require ($dh.code -eq 0 -and $dh.cli -like '*PvCard --history') 'describe --history endpoint'
    $css = Api 'describe' @{ path = $module; name = 'PvCard'; css = $true; history = $true }
    Require ($css.code -eq 0 -and $css.output.styleSheet -match 'pv-card' -and $css.cli -like '*PvCard --css') 'describe --css endpoint (no --history with it)'
    $validate = Api 'validate' @{ path = $module }
    $noHandler = @($validate.output.warnings | Where-Object id -eq 'NoErrorHandlingInFlow')
    Require ($validate.code -in 0, 1 -and $noHandler.Count -eq 1 -and $noHandler[0].hint -and $validate.cli -like 'oml validate * --warnings') 'validate endpoint'

    # Project settings (Work with agents > Config): oml config show and set, one key at a time, in a folder of its own.
    # (Outside every project: the run config above the test folders would be this folder's project otherwise.)
    $cfgDir = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) "oml-cli-test-dash-$id-config"
    New-Item -ItemType Directory -Force $cfgDir | Out-Null
    $shown = Api "config?dir=$([uri]::EscapeDataString($cfgDir))"
    Require ($shown.code -eq 0 -and @($shown.output.settings).Count -ge 40 -and $shown.output.file -match 'not there yet' -and $shown.cli -like 'oml config show --dir *') "config show: $($shown | ConvertTo-Json -Depth 3 -Compress)"
    $set = Api 'config/set' @{ dir = $cfgDir; key = 'testing.browser'; value = 'off' }
    $saved = (Get-Content (Join-Path $cfgDir '.oml\oml-config.json') -Raw) -replace '(?m)^\s*//.*$', '' | ConvertFrom-Json
    Require ($set.code -eq 0 -and $saved.testing.browser -eq 'off') "config set: $($set | ConvertTo-Json -Depth 3 -Compress)"
    # The impact report is English only: no reports.* setting to show or set, and map/list names no report language.
    Require (@($shown.output.settings | Where-Object { $_.key -like 'reports.*' }).Count -eq 0) "config show still lists a reports.* setting: $(@($shown.output.settings | Where-Object { $_.key -like 'reports.*' }) | ConvertTo-Json -Compress)"
    $noLang = Api 'config/set' @{ dir = $cfgDir; key = 'reports.language'; value = 'en' }
    Require ($noLang.code -ne 0) "config set reports.language must be refused (no such setting): $($noLang | ConvertTo-Json -Depth 3 -Compress)"
    $maps = Api 'map/list'
    Require ($null -eq $maps.PSObject.Properties['reportsLanguage']) "map/list still names a report language: $($maps | ConvertTo-Json -Depth 3 -Compress)"
    $locked = Api 'config/set' @{ dir = $cfgDir; key = 'hooks.omlWrites'; value = 'off' }
    Require ($locked.code -ne 0) 'config set: a locked setting stays on'
    $badNumber = Api 'config/set' @{ dir = $cfgDir; key = 'performance.warmWorkers'; value = '99' }
    Require ($badNumber.code -ne 0) 'config set: a number out of range is refused'
    Refused 'config/set' @{ dir = $cfgDir; key = 'checks browser'; value = 'on' } 'config set with a bad key'
    Refused 'config/set' @{ dir = $cfgDir; key = 'testing.browser'; value = '--dir' } 'config set with an option as the value'
    Refused 'config/set' @{ dir = (Join-Path $Tmp 'no-such-project'); key = 'testing.browser'; value = 'oml' } 'config set in a missing folder'
    $oldKey = Api 'config/set' @{ dir = $cfgDir; key = 'checks.browser'; value = 'off' }
    Require ($oldKey.code -ne 0 -and ($oldKey | ConvertTo-Json -Depth 4 -Compress) -match 'testing\.browser') "config set of an old test key must be refused and name testing.browser: $($oldKey | ConvertTo-Json -Depth 3 -Compress)"
    Remove-Item -LiteralPath $cfgDir -Recurse -Force
    Write-Host 'ok   dashboard: project settings (config show, set, host clean-up, locked, range and input refusals)'

    # Settings are per project: every setting shows its source (default or project), a change goes to the picked project's
    # file, which becomes whole (every setting, comments); the old per-user file (APPDATA\oml-cli, a scratch one here) is
    # never read or written, and the page gets one line about it; a scope is no option any more.
    $gDir = Join-Path $Tmp "dash-$id-gconfig"; New-Item -ItemType Directory -Force (Join-Path $gDir '.oml') | Out-Null
    Set-Content (Join-Path $gDir '.oml\oml-config.json') '{ "checks": { "review": false }, "performance": { "warm": false }, "usage": { "log": false } }' -Encoding utf8NoBOM
    $oldGlobal = Join-Path $env:APPDATA 'oml-cli\oml-config.json'; New-Item -ItemType Directory -Force (Split-Path $oldGlobal) | Out-Null
    Set-Content $oldGlobal '{ "checks": { "browser": false } }' -Encoding utf8NoBOM
    $shown = Api "config?dir=$([uri]::EscapeDataString($gDir))"
    $rowOf = { param($k) @($shown.output.settings | Where-Object key -eq $k)[0] }
    Require ((& $rowOf 'checks.review').source -eq 'project' -and (& $rowOf 'testing.browser').source -eq 'default' -and (& $rowOf 'testing.browser').value -eq 'oml' -and $null -eq $shown.globalFile) "config show sources: $($shown.output.settings | Select-Object -First 3 | ConvertTo-Json -Compress)"
    Require ($shown.output.oldGlobal -like "*$oldGlobal*" -and $shown.output.oldGlobal -like '*oml config set testing.browser off*') "the old per-user file is named with the command: $($shown.output.oldGlobal)"
    $pSet = Api 'config/set' @{ key = 'checks.uiChecklist'; value = 'off'; dir = $gDir }
    Require ($pSet.code -eq 0 -and $pSet.output.file -eq (Join-Path $gDir '.oml\oml-config.json') -and ((Get-Content (Join-Path $gDir '.oml\oml-config.json') -Raw) -match '"uiChecklist": false') -and ((Get-Content (Join-Path $gDir '.oml\oml-config.json') -Raw) -match '(?m)^    // Follow oml doc ui-checklist')) "config set: $($pSet | ConvertTo-Json -Depth 3 -Compress)"
    Require ((Get-Content $oldGlobal -Raw).Trim() -ceq '{ "checks": { "browser": false } }') 'the old per-user file was changed'
    $shown = Api "config?dir=$([uri]::EscapeDataString($gDir))"
    Require ((& $rowOf 'testing.browser').value -eq 'oml' -and (& $rowOf 'checks.uiChecklist').value -eq 'false') 'the page sees the project values, not the old file'
    $gPreset = Api 'config/preset' @{ name = 'solo'; scope = 'global'; dryRun = $true; dir = $gDir }
    Require ($gPreset.code -eq 0 -and $gPreset.cli -notmatch '--global') "config preset ignores a scope: $($gPreset | ConvertTo-Json -Depth 3 -Compress)"
    Remove-Item -LiteralPath $gDir -Recurse -Force; Remove-Item -LiteralPath $oldGlobal -Force
    Write-Host 'ok   dashboard: config shows each value''s source, writes the whole project file, and only names the old per-user file'

    # The project picker: the start project and the recent ones (a gone folder drops out); a change for a picked project
    # lands in that project's file only; another folder is checked, and config init makes it a project.
    $projects = Api 'projects'
    $listed = @($projects.projects | ForEach-Object { $_.path })
    Require ($projects.start -eq $startProject -and $projects.projects[0].from -eq 'start' -and $listed -contains $recentProject -and $listed -contains $codeProject -and
        -not ($listed -match '-gone$') -and @($projects.projects | Where-Object path -eq $recentProject)[0].name -eq (Split-Path $recentProject -Leaf)) "projects: $($projects | ConvertTo-Json -Depth 4 -Compress)"
    $startBefore = Get-Content -LiteralPath (Join-Path $startProject '.oml\oml-config.json') -Raw
    $pickedSet = Api 'config/set' @{ dir = $recentProject; key = 'testing.browser'; value = 'off' }
    Require ($pickedSet.code -eq 0 -and $pickedSet.output.file -eq (Join-Path $recentProject '.oml\oml-config.json') -and ((Get-Content -LiteralPath $pickedSet.output.file -Raw) -replace '(?m)^\s*//.*$', '' | ConvertFrom-Json).testing.browser -eq 'off' -and
        (Get-Content -LiteralPath (Join-Path $startProject '.oml\oml-config.json') -Raw) -eq $startBefore) "config set for a picked project: $($pickedSet | ConvertTo-Json -Depth 3 -Compress)"
    $plain = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) "oml-cli-test-dash-$id-plain"; New-Item -ItemType Directory -Force $plain | Out-Null
    $checked = Api 'projects/check' @{ dir = $plain }
    Require ($checked.project -eq $false -and $checked.folder -eq $plain) "projects/check of a plain folder: $($checked | ConvertTo-Json -Compress)"
    $inited = Api 'config/init' @{ dir = $plain }
    Require ($inited.code -eq 0 -and (Test-Path -LiteralPath (Join-Path $plain '.oml\oml-config.json')) -and $inited.entry.path -eq $plain -and @((Api 'projects').projects.path) -contains $plain) "config init: $($inited | ConvertTo-Json -Depth 3 -Compress)"
    Require ((Api 'projects/check' @{ dir = $recentProject }).entry.path -eq $recentProject) 'projects/check of a project'
    Refused 'projects/check' @{ dir = (Join-Path $Tmp 'no-such-project') } 'projects/check of a missing folder'
    # Presets: with the CLI commands, the list and a dry run that writes nothing; without them, a quiet "not available".
    $presets = Api "config/presets?dir=$([uri]::EscapeDataString($recentProject))"
    if ($presets.available) {
        Require (@($presets.output.presets).Count -ge 4 -and $presets.output.presets[0].name) "config presets: $($presets | ConvertTo-Json -Depth 4 -Compress)"
        $before = Get-Content -LiteralPath $pickedSet.output.file -Raw
        $dry = Api 'config/preset' @{ dir = $recentProject; name = $presets.output.presets[0].name; dryRun = $true }
        Require ($dry.code -eq 0 -and $dry.cli -like '*--dry-run' -and (Get-Content -LiteralPath $pickedSet.output.file -Raw) -eq $before) "config preset --dry-run: $($dry | ConvertTo-Json -Depth 4 -Compress)"
    } else {
        Require ($presets.available -eq $false -and $presets.output.error -match '^Unknown') "config presets without the CLI command: $($presets | ConvertTo-Json -Depth 3 -Compress)"
        Require ((Api 'config/preset' @{ dir = $recentProject; name = 'careful'; dryRun = $true }).available -eq $false) 'config preset without the CLI command'
    }
    Refused 'config/preset' @{ dir = $recentProject; name = '--force' } 'config preset with an option as the name'
    # Log clearing: by allow-list key only. The usage log and its .1 go; the file beside them and the memory stay.
    $usageInfo = Api 'logs?log=usage'
    Require (@($usageInfo.files).Count -eq 2 -and $usageInfo.files -contains $usageLog -and $usageInfo.files -contains "$usageLog.1") "logs?log=usage: $($usageInfo | ConvertTo-Json -Compress)"
    $cleared = Api 'logs/clear' @{ log = 'usage' }
    Require (@($cleared.deleted).Count -eq 2 -and -not (Test-Path -LiteralPath $usageLog) -and -not (Test-Path -LiteralPath "$usageLog.1") -and (Test-Path -LiteralPath (Join-Path $logFolder 'keep.txt')) -and
        (Test-Path -LiteralPath $memoryLog)) "logs/clear usage: $($cleared | ConvertTo-Json -Compress)"
    # Code mode: the finished program's log goes, the one that waits for an approval stays.
    $codeCleared = Api 'logs/clear' @{ log = 'code'; dir = $codeProject }
    $codeAfter = Api "code?dir=$([uri]::EscapeDataString($codeProject))"
    Require (@($codeCleared.deleted).Count -eq 1 -and $codeCleared.kept -eq 1 -and @($codeAfter.programs).Count -eq 1 -and $codeAfter.programs[0].status -eq 'paused') "logs/clear code: $($codeCleared | ConvertTo-Json -Compress)"
    foreach ($bad in @(@{ log = 'memory' }, @{ log = '..\usage' }, @{ log = $usageLog }, @{ log = 'staged' }, @{}, @{ log = 'code'; dir = $plain + '-unknown' })) { Refused 'logs/clear' $bad "logs/clear $($bad | ConvertTo-Json -Compress)" }
    $unknownProject = Join-Path $Tmp "dash-$id-unknown"; New-Item -ItemType Directory -Force (Join-Path $unknownProject '.oml\codemode') | Out-Null
    Set-Content -LiteralPath (Join-Path $unknownProject '.oml\codemode.json') -Value '{}' -Encoding utf8NoBOM
    Refused 'logs/clear' @{ log = 'code'; dir = $unknownProject } 'logs/clear code of a project the dashboard does not know'
    Refused 'logs?log=doc-cache' $null 'logs of a key not in the allow-list'
    Require ((Test-Path -LiteralPath $memoryLog) -and (Test-Path -LiteralPath (Join-Path $executions 'ex_20261123T091502000001_a1b2.jsonl'))) 'log clearing removed data'
    Write-Host 'ok   dashboard: project picker (start, recent, gone, another folder, init), settings of the picked project, presets or their quiet note, log clearing by allow-list only'

    # Timings, and a tree depth that is not a number.
    $timed = Api 'inspect' @{ path = $module; timings = $true }
    Require ($timed.code -eq 0 -and $timed.output.timings.total -gt 0 -and $timed.cli -like '*--timings') 'inspect with timings'
    $timedDocs = Api 'search' @{ q = 'entity'; timings = $true }
    Require ($timedDocs.code -eq 0 -and $timedDocs.cli -notlike '*--timings*') 'timings must not reach the launcher commands'
    Refused 'tree' @{ path = $module; name = 'PvCard'; depth = 'x' } 'a tree depth that is not a number'
    # The work folders this check made (one per action, under the dashboard work folder).
    if ($review.folder) { Remove-Item $review.folder -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host 'ok   dashboard: review, search, doc/open, warn, find --text, tree, history, css, validate, timings; check, OpenAPI and test bdd are CLI only'

    # Screenshots, when a browser exists.
    if ($browser) {
        $shots = @()
        $m = [uri]::EscapeDataString($module)
        $targets = @(@{ page = 'home'; hash = '#/home' }, @{ page = 'tools'; hash = '#/tools?tool=images'; expect = 'Fonts to WOFF2' },
            @{ page = 'dif'; hash = "#/dif?file=$([uri]::EscapeDataString($difFile))&selftest=1"; expect = 'ShowCard' },
            @{ page = 'modules'; hash = '#/modules'; expect = 'Modules in use' }, @{ page = 'architecture'; hash = '#/architecture' }, @{ page = 'impact'; hash = '#/impact'; expect = 'Pick the element' },
            @{ page = 'learned'; hash = "#/learned"; expect = 'Show replaced' }) +
            @('agents', 'recipes', 'activity', 'watch', 'check' | ForEach-Object { @{ page = $_; hash = "#/$_"; themes = @('light') } }) +
            # Check from a link: the module in the address and run=1 check it at once (Home's one-click "Check <module>").
            @(@{ page = 'check'; hash = "#/check?module=$m&run=1"; themes = @('dark'); expect = 'oml check'; shot = 'check-run' }) +
            # Settings, with its DOM self-test: a save keeps the scroll position, the row and the focus.
            @(@{ page = 'config'; hash = '#/config?selftest=1'; themes = @('light'); expect = 'Checks agents run' }) +
            @(@{ page = 'activity'; hash = '#/afk'; themes = @('dark'); shot = 'activity-session'; expect = 'No session report yet' }) +
            # Old addresses of removed pages open where the thing is now.
            @(@{ page = 'tools'; hash = '#/assets'; themes = @('light'); expect = 'Fonts to WOFF2'; shot = 'assets-moved' },
              @{ page = 'check'; hash = "#/explorer?module=$m"; themes = @('light'); shot = 'explorer-moved' })
        foreach ($target in $targets) {
            foreach ($theme in $(if ($target.themes) { $target.themes } else { 'light', 'dark' })) {
                $png = Join-Path $Tmp "dashboard-$(if ($target.shot) { $target.shot } else { $target.page })-$theme.png"
                $profile = Join-Path $Tmp "dash-profile-$([guid]::NewGuid().ToString('N'))"
                $dom = Join-Path $Tmp "dashboard-$(if ($target.shot) { $target.shot } else { $target.page })-$theme.html"
                $address = "$base/?key=$key&theme=$theme$($target.hash)"
                # Under regress load a page can miss the 20 s render budget (the first module load is the slowest):
                # a page that is not ready gets one more try with 40 s.
                foreach ($budget in 20000, 40000) {
                    $arguments = @('--headless=new', '--disable-gpu', '--no-first-run', '--hide-scrollbars', "--user-data-dir=`"$profile`"", '--window-size=1440,1000',
                        "--virtual-time-budget=$budget", "--screenshot=`"$png`"", '--dump-dom', "`"$address`"")
                    # A cold browser start can stall under load: one retry, killing the whole browser tree first.
                    foreach ($attempt in 1, 2) {
                        $run = Start-Process -FilePath $browser -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $dom -RedirectStandardError "$dom.err"
                        if ($run.WaitForExit(60000)) { break }
                        & taskkill /T /F /PID $run.Id 2>&1 | Out-Null
                        if ($attempt -eq 2) { throw "Browser timed out twice on $($target.page) $theme" }
                    }
                    $text = ''
                    for ($i = 0; $i -lt 50 -and $text -notmatch '</html>'; $i++) { Start-Sleep -Milliseconds 100; $text = Get-Content $dom -Raw -ErrorAction SilentlyContinue }
                    Remove-Item $profile -Recurse -Force -ErrorAction SilentlyContinue
                    if ($text -match "data-ready=`"$($target.page)`"") { break }
                }
                Require ($text -match 'data-js-errors="0"') "JavaScript errors on $($target.page) ($theme): $([regex]::Match($text, 'data-js-errors="\d+"').Value)"
                Require ($text -match "data-ready=`"$($target.page)`"" -and $text -match "data-theme=`"$theme`"") "Page $($target.page) ($theme) did not finish rendering"
                Require ((Test-Path $png) -and (Get-Item $png).Length -gt 5000) "No screenshot for $($target.page) ($theme)"
                if ($target.expect) { Require ($text -match [regex]::Escape($target.expect)) "Page $($target.page) ($theme) does not show '$($target.expect)'" }
                $shots += $png
            }
        }
        # Dif: an element link opens describe, a selection gets a comment that copies as a numbered list, the review fence runs.
        foreach ($theme in 'light', 'dark') {
            $difDom = Get-Content (Join-Path $Tmp "dashboard-dif-$theme.html") -Raw
            Require ($difDom -match 'data-selftest="ok"') "Dif self-test ($theme): $([regex]::Match($difDom, 'data-selftest="[^"]*"').Value)"
            Require ($difDom -match 'class="dif-gallery side-by-side"' -and $difDom -match 'data-selftest-media="loaded=3 missing=1"' -and $difDom -match 'dif-missing') "Dif page ($theme): gallery images did not load ($([regex]::Match($difDom, 'data-selftest-media="[^"]*"').Value))"
            Require ($difDom -match 'class="dif-row add"' -and $difDom -match 'Review: ' -and $difDom -match 'PvCard') "Dif page ($theme): call stack, review or element link missing"
            Require ($difDom -match 'class="flow-svg"' -and $difDom -match 'flow-node add') "Dif page ($theme): flow diff diagram missing"
        }
        # The sidebar order on screen equals nav.js (the single place that defines it).
        $navJs = Get-Content (Join-Path $web 'nav.js') -Raw
        $expectedNav = @([regex]::Matches($navJs, "ids: \[([^\]]*)\]") | ForEach-Object {
            $_.Groups[1].Value -split ',' | ForEach-Object { $_.Trim().Trim("'") } } | Where-Object { $_ })
        $actualNav = @([regex]::Matches((Get-Content (Join-Path $Tmp 'dashboard-home-light.html') -Raw), '<a class="nav-link"[^>]*data-id="([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
        Require (($expectedNav -join ',') -eq ($actualNav -join ',')) "nav.js order differs from the sidebar on screen: expected [$($expectedNav -join ', ')] got [$($actualNav -join ', ')]"
        # Every sidebar page has an icon: the sidebar draws icon(id) from core/dom.js ICONS.
        $domJs = Get-Content (Join-Path $web 'core/dom.js') -Raw
        foreach ($navId in $expectedNav) { Require ($domJs -match "(?m)^\s+$navId\s*:\s*'") "sidebar page '$navId' has no icon in core/dom.js ICONS" }
        # Ready prompts: exactly four cards, each with Copy; no small-task or architect prompt.
        $recipesDom = Get-Content (Join-Path $Tmp 'dashboard-recipes-light.html') -Raw
        Require ((@([regex]::Matches($recipesDom, 'data-prompt="([a-z]+)"') | ForEach-Object { $_.Groups[1].Value }) -join ',') -eq 'first,update,continue,compact') 'Ready prompts: not exactly First, Update, Continue and Compact'
        Require ($recipesDom -match 'Copy the First prompt' -and $recipesDom -match 'Copy the Continue prompt' -and $recipesDom -match 'Copy the Compact prompt' -and $recipesDom -notmatch 'Small task|Architect task') 'Ready prompts: a Copy button is missing, or an old prompt is still there'
        Require ($allJs -notmatch "label: 'Write a task'") 'Work with agents still offers Write a task'
        # Settings: the picker lists the start and a recent project and opens the start one; presets or their quiet note;
        # the DOM self-test: a save keeps the scroll position, the row and the focus.
        $configDom = Get-Content (Join-Path $Tmp 'dashboard-config-light.html') -Raw
        Require ($configDom -match 'id="cfg-project"' -and $configDom -match [regex]::Escape("data-project=`"$startProject`"") -and $configDom -match [regex]::Escape("<option value=`"$recentProject`"") -and
            $configDom -match 'data-presets="(on|off)"' -and $configDom -match 'id="cfg-filter"' -and $configDom -match 'data-group="top"') "Settings page: picker, picked project, search, Most used or presets missing"
        Require ($configDom -match 'data-group="studio"' -and $configDom -match 'id="cfg-project-prefix"' -and
            $configDom -match 'id="cfg-performance-prefetch"' -and $configDom -match 'id="cfg-library-autoUpdate"') 'Missing Studio and library settings'
        Require ($configDom -match 'data-selftest="ok"') "Settings self-test (a save keeps the scroll and the focus): $([regex]::Match($configDom, 'data-selftest="[^"]*"').Value)"
        $activityDom = Get-Content (Join-Path $Tmp 'dashboard-activity-light.html') -Raw
        Require ($activityDom -match 'data-log="usage"' -and $activityDom -match 'data-log="code"') 'Agent activity: a Clear button per log is missing'
        Require ($activityDom -match 'id="activity-scope-all"' -and $activityDom -match 'usage log · 1 module of') 'Agent activity: the all-projects switch or the scope line is missing'
        Require ($activityDom -match '>Kind<' -and $activityDom -match '>Problem<' -and $activityDom -match '>Summary<' -and $activityDom -match '>Last session<') 'Agent activity: one table with both kinds, or the three tabs, missing'
        # Check a module has its own module picker.
        $checkDom = Get-Content (Join-Path $Tmp 'dashboard-check-light.html') -Raw
        Require ($checkDom -match 'id="check-picker"' -and $checkDom -match 'class="module-chooser"' -and $checkDom -match 'Choose a file' -and $checkDom -match 'From a folder') 'Check a module: its own module picker is missing'
        # Home: the five actions, the setup line, the figures with their provenance; no approve button anywhere; no
        # Connect panel or environment score anywhere in the pages.
        $homeDom = Get-Content (Join-Path $Tmp 'dashboard-home-light.html') -Raw
        foreach ($act in 'act-watch', 'act-check', 'act-impact', 'act-agent', 'act-settings') { Require ($homeDom -match "id=`"$act`"") "Home: action $act missing" }
        Require ($homeDom -match 'id="home-scope-all"' -and $homeDom -match 'class="setup-details"' -and $homeDom -match 'class="prov"' -and $homeDom -match 'id="setup-studio"') 'Home: scope switch, setup line, Service Studio line or provenance line missing'
        $allDom = @(Get-ChildItem $Tmp -Filter 'dashboard-*.html' | ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n"
        Require ($allDom -notmatch '>\s*Approve\s*<' -and $allJs -notmatch "api\('code/approve") 'An approve button or call exists: approving a code-mode program stays in the terminal'
        $traces = [regex]::Matches($allDom, '(?i)(environment score|connect-panel|module explorer|working set|href="#/explorer")') | ForEach-Object Value | Sort-Object -Unique
        Require (@($traces).Count -eq 0) "Pages still name: $($traces -join ', ')"
        # No page has a field for a typed path: the folder picker gives every path.
        Require ($allDom -notmatch 'placeholder="C:\\') 'A page still asks for a typed path'
        # Developer tools: back in the sidebar, no spec check, XML right under JSON.
        $toolsDom = Get-Content (Join-Path $Tmp 'dashboard-tools-light.html') -Raw
        $toolIds = @([regex]::Matches($toolsDom, '<button type="button" data-id="([a-z0-9-]+)"') | ForEach-Object { $_.Groups[1].Value })
        Require ($toolIds -notcontains 'spec' -and [array]::IndexOf($toolIds, 'xml') -eq [array]::IndexOf($toolIds, 'json') + 1) "Developer tools order: $($toolIds -join ', ')"
        # Empty states are never dead ends: each has its next step (a button, a link or a command).
        foreach ($emptyPage in 'check', 'architecture') {
            $d = Get-Content (Join-Path $Tmp "dashboard-$emptyPage-light.html") -Raw
            $boxes = [regex]::Matches($d, '<div class="empty" role="status">')
            Require ($boxes.Count -ge 1 -and $d -match 'class="empty-actions"') "Empty state on $emptyPage has no next step"
        }
        $runDom = Get-Content (Join-Path $Tmp 'dashboard-check-run-dark.html') -Raw
        Require ($runDom -match 'oml check · ' -and $runDom -match 'class="figures"') 'Check from a link did not show its result'
        foreach ($theme in 'light', 'dark') {
            Require ((Get-Content (Join-Path $Tmp "dashboard-modules-$theme.html") -Raw) -match 'Modules in use') "Get modules page ($theme)"
        }
        Write-Host "ok   dashboard pages (home, tools with its self-test of every tool and the shared table, agents, dif, modules, architecture, impact, memories, settings with its save self-test; the rest in light; old #/assets and #/explorer links): no JavaScript errors, screenshots $($shots -join ', ')"
    } else { Write-Host 'skip dashboard screenshots: no Edge or Chrome' }

    Require ((Token-State) -eq $tokensBefore) 'The dashboard created or changed a Service Studio session token without a click'
    Write-Host 'ok   dashboard: no Service Studio session token without a click'

    # Stop cleanly.
    $stop = Api 'shutdown' @{}
    Require $stop.stopping 'shutdown endpoint'
    Require ($process.WaitForExit(15000)) 'oml dashboard did not stop'
    Require ($process.ExitCode -eq 0) "oml dashboard stopped with exit code $($process.ExitCode)"
} finally {
    if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    $env:LOCALAPPDATA = $localSaved; $env:APPDATA = $appDataSaved
}
Write-Host 'ok   dashboard stopped cleanly'
} finally {
    # The junction media\jump points at dash-<id>-outside: delete the link itself, then the tree.
    foreach ($outside in $cfgDir, $plain) { if ($outside -and (Test-Path -LiteralPath $outside)) { Remove-Item -LiteralPath $outside -Recurse -Force -ErrorAction SilentlyContinue } }
    Remove-TestWorkFolder $Tmp
}
