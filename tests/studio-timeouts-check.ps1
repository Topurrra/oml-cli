param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all')   # functional: no timing assertion; timing: they are enforced (the unit runs whole)
# How long oml waits for Service Studio's MCP server, and what it says when Service Studio's own timeout (or another OML_TOOL_*
# error) answers: against the local mock (tests/studio-mock.ps1), never a real Service Studio. Service Studio's Settings.xml is a
# fake one under a redirected LOCALAPPDATA; it also holds a sensitive element that must never show up anywhere. The doctor lines
# for these settings, and the connections oml does not make (every connection brings Service Studio to the front).
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'studio-timeouts'
function Assert($ok, $what) { if (-not $ok) { throw $what } }
$savedLocalAppData = $env:LOCALAPPDATA
$job = $null; $tokens = @(); $listener = $null
# The mock's address is the key outsystems.mcpServer of the project config of the folder oml runs in (Set-TestConfig).
$runDir = Join-Path $Tmp 'run'
function Use-Port([int]$p) { Set-TestConfig $runDir @{ 'outsystems.mcpServer' = "http://127.0.0.1:$p/mcp" } }
function In-Run([scriptblock]$block) { Push-Location $runDir; try { & $block } finally { Pop-Location } }
try {
  $secret = 'SECRET-VALUE-NEVER-READ'
  $readyFile = Join-Path $Tmp 'ready.txt'; $problems = Join-Path $Tmp 'problems.txt'; $calls = Join-Path $Tmp 'calls.txt'
  $started = Start-OnFreePorts 'Studio mock' -Count 2 -Start { param($port)
    Set-Content $calls ''
    Remove-Item $readyFile -ErrorAction SilentlyContinue
    Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-mock.ps1') -ArgumentList $port, $readyFile, $problems, $calls
  } -Ready { Test-Path $readyFile }
  $port = $started.Port; $job = $started.Handle
  $tokenDir = Join-Path ([IO.Path]::GetTempPath()) 'oml-cli'
  $tokens = @((Join-Path $tokenDir "studio-token-$port"), (Join-Path $tokenDir "studio-token-$($port + 1)"))
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }

  # Service Studio's Settings.xml in a redirected %LOCALAPPDATA%; the five elements oml reads sit next to each other and next to a secret.
  $appData = Join-Path $Tmp 'localappdata'
  $settingsDir = Join-Path $appData 'OutSystems\ServiceStudio 11 XPlatform Stable'
  $settings = Join-Path $settingsDir 'Settings.xml'
  function Set-Settings([int]$Read, [int]$Write, [string]$Merge = 'false', [int]$McpPort = 41820) {
    New-Item -ItemType Directory -Force $settingsDir | Out-Null
    @"
<?xml version="1.0" encoding="utf-8"?>
<Settings>
  <ApiToken>$secret</ApiToken>
  <McpAutoStartEnabled>true</McpAutoStartEnabled>
  <McpServerPort>$McpPort</McpServerPort>
  <McpAutoMergeAndPublishAllowed>$Merge</McpAutoMergeAndPublishAllowed>
  <McpOmlToolReadTimeoutInSeconds>$Read</McpOmlToolReadTimeoutInSeconds>
  <McpOmlToolWriteTimeoutInSeconds>$Write</McpOmlToolWriteTimeoutInSeconds>
</Settings>
"@ | Set-Content -LiteralPath $settings -Encoding utf8
  }
  $env:LOCALAPPDATA = $appData

  function Run([int]$offset, [string[]]$a) {
    Use-Port ($port + $offset)
    Push-Location $runDir
    try { $out = & $Oml @a 2>&1 | Out-String; $code = $LASTEXITCODE } finally { Pop-Location }
    [pscustomobject]@{ Exit = $code; Out = $out }
  }
  function QueryArgs([string]$code) { @('query', 'Orders', "Root { Name } # OMLTOOL:$code", '--live') }

  # 1. Service Studio's own timeout fires: the message names the tool, the seconds from Settings.xml and its kind (Read or Write).
  Set-Settings -Read 70 -Write 200
  $r = Run 1 (QueryArgs 'TIMEOUT')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'Service Studio stopped runQuery after 70 s \(its Read timeout\)' -and $r.Out -match "Raise it in Service Studio's AI agent configuration dialog" -and $r.Out -match 'run the same command again') "OML_TOOL_TIMEOUT of a read tool: $($r.Out)"
  $r = Run 1 @('publish', 'Customers')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'Service Studio stopped omlPublish after 200 s \(its Write timeout\)' -and $r.Out -match 'MCP Configuration') "OML_TOOL_TIMEOUT of a write tool: $($r.Out)"
  Write-Host 'ok   studio timeouts: OML_TOOL_TIMEOUT names the tool, the Read or Write timeout from Settings.xml, and the dialog to raise it in'

  # 2. Without the file, and with a file that has none of the keys or is broken: 120 s read, 300 s write.
  Remove-Item -LiteralPath $settingsDir -Recurse -Force
  $r = Run 1 (QueryArgs 'TIMEOUT')
  Assert ($r.Out -match 'stopped runQuery after 120 s \(its Read timeout\)') "default read timeout without Settings.xml: $($r.Out)"
  $r = Run 1 @('publish', 'Customers')
  Assert ($r.Out -match 'stopped omlPublish after 300 s \(its Write timeout\)') "default write timeout without Settings.xml: $($r.Out)"
  New-Item -ItemType Directory -Force $settingsDir | Out-Null
  '<Settings><Other>1</Other></Settings>' | Set-Content -LiteralPath $settings
  $r = Run 1 (QueryArgs 'TIMEOUT')
  Assert ($r.Out -match 'stopped runQuery after 120 s') "default read timeout with a Settings.xml without the keys: $($r.Out)"
  '<Settings><broken' | Set-Content -LiteralPath $settings
  $r = Run 1 (QueryArgs 'TIMEOUT')
  Assert ($r.Out -match 'stopped runQuery after 120 s') "default read timeout with a broken Settings.xml: $($r.Out)"
  Write-Host 'ok   studio timeouts: 120 s read and 300 s write when Settings.xml or its keys are missing or unreadable'

  # 3. Every other OML_TOOL_* code: one message with the exact thing to do, and Service Studio's own words kept.
  Set-Settings -Read 70 -Write 200
  $expect = [ordered]@{
    CODE_REJECTED = 'Service Studio rejected the code that runQuery sent.*oml doctor --selftest'
    HOST_FAILURE = "Service Studio's tool host failed while it ran runQuery.*Restart Service Studio"
    INTEGRITY_CHECK_FAILED = 'integrity check failed for runQuery.*Repair or reinstall Service Studio'
    PROTOCOL_ERROR = 'do not agree on the message format of runQuery.*Update Service Studio and oml'
    UNAVAILABLE = 'OML tools are not available for runQuery.*Open the module in Service Studio'
    # oml query --live shows a failed query as a ModelQL error: it strips the "runQuery: " prefix this message keeps.
    VERB_FAILURE = 'ModelQL: OML_TOOL_VERB_FAILURE: simulated by the mock\..*the tool itself failed.*fix what the message names'
  }
  foreach ($code in $expect.Keys) {
    $r = Run 1 (QueryArgs $code)
    Assert ($r.Exit -eq 2 -and $r.Out -match $expect[$code] -and $r.Out -match 'run the same command again' -and ($code -eq 'VERB_FAILURE' -or $r.Out -match "Service Studio said: OML_TOOL_$code")) "OML_TOOL_$code message: $($r.Out)"
  }
  Write-Host 'ok   studio timeouts: each other OML_TOOL_* code has its own message with the fix'

  # 4. A Service Studio that does not answer at all: oml waits the tool's own timeout plus 30 s (not 15 minutes), then says so.
  Set-Settings -Read 1 -Write 200
  # The whole case is a 31 s wait with a time window, so it is a timing part (the other cases do not wait).
  if ($Parts -ne 'functional') {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $r = Run 1 @('query', 'Orders', 'Root { Name } # OMLHANG', '--live')
    $watch.Stop()
    Assert ($r.Exit -eq 2 -and $r.Out -match 'Service Studio did not answer runQuery within 31 s \(its own timeout of 1 s plus 30 s\)' -and $r.Out -match 'Answer any dialog in Service Studio, then run the same command again') "a hung Service Studio: $($r.Out)"
    Assert ($watch.Elapsed.TotalSeconds -ge 30 -and $watch.Elapsed.TotalSeconds -lt 55) "the wait was $([int]$watch.Elapsed.TotalSeconds) s, expected 31 s (Read 1 s + 30 s)"
    Write-Host "ok   studio timeouts: a hung Service Studio is waited for Read timeout + 30 s ($([int]$watch.Elapsed.TotalSeconds) s here), then reported"
  }

  # 5. oml doctor: the timeouts, the publish permission and a port that differs from outsystems.mcpServer; the secret never appears.
  function Doctor-Settings {
    $text = (In-Run { & $Oml doctor 2>$null }) -join "`n"
    $script:doctorText = $text
    ($text | ConvertFrom-Json).checks | Where-Object { $_.name -eq 'studioSettings' }
  }
  Use-Port $port   # the port oml uses: the same as the setting below, or not
  Set-Settings -Read 70 -Write 200 -Merge 'false' -McpPort 41999
  $c = Doctor-Settings
  Assert ($c.status -eq 'warn' -and $c.detail -match 'Read 70 s, Write 200 s; oml waits 100 s and 230 s' -and $c.detail -match 'oml publish will need your approval in Service Studio' -and
          $c.detail -match "set to port 41999, but oml uses port $port" -and $c.fix -match 'allow automatic merge and publish' -and $c.fix -match 'oml config set outsystems.mcpServer http://127.0.0.1:41999/mcp') "doctor with publish not allowed and another port: $($c | ConvertTo-Json -Compress)"
  Assert (-not $doctorText.Contains($secret)) 'doctor printed an element oml must not read'
  Set-Settings -Read 70 -Write 200 -Merge 'true' -McpPort $port
  $c = Doctor-Settings
  Assert ($c.status -eq 'ok' -and $c.detail -match 'Automatic merge and publish is allowed' -and $c.detail -notmatch 'set to port' -and -not $c.fix) "doctor with publish allowed and the same port: $($c | ConvertTo-Json -Compress)"
  Remove-Item -LiteralPath $settingsDir -Recurse -Force
  $c = Doctor-Settings
  Assert ($null -eq $c) "doctor without Settings.xml still has a studioSettings line: $($c | ConvertTo-Json -Compress)"
  Write-Host 'ok   studio timeouts: doctor shows the timeouts, warns when publish needs approval or the port differs, and is silent without Settings.xml'

  # 6. Connections oml does not make. A bare listener stands for Service Studio: a connection is an accepted socket.
  $free = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $free.Start(); $freePort = $free.LocalEndpoint.Port; $free.Stop()
  $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $freePort); $listener.Start()
  Use-Port $freePort
  # doctor only checks that the port accepts a connection: it sends no MCP message (initialize brings Service Studio to the front).
  $accepting = $listener.AcceptTcpClientAsync()
  $studioMcp = ((In-Run { & $Oml doctor 2>$null }) -join "`n" | ConvertFrom-Json).checks | Where-Object { $_.name -eq 'studioMcp' }
  Assert ($studioMcp.detail -match 'accepts connections') "doctor studioMcp with a listening port: $($studioMcp | ConvertTo-Json -Compress)"
  Assert ($accepting.Wait(3000)) 'doctor did not connect to the port'
  $stream = $accepting.Result.GetStream(); Start-Sleep -Milliseconds 200
  Assert (-not $stream.DataAvailable) 'doctor sent bytes to the MCP port (an MCP initialize brings Service Studio to the front)'
  $accepting.Result.Dispose()
  # A publish of a .oml file that does not exist is refused before oml connects.
  $r = In-Run { & $Oml publish (Join-Path $Tmp 'NoSuchModule.oml') 2>&1 | Out-String }
  Assert ($LASTEXITCODE -eq 2 -and $r -match 'File not found') "publish of a missing file: $r"
  Assert (-not $listener.Pending()) 'publish of a missing .oml file connected to Service Studio before it refused'
  Write-Host 'ok   studio timeouts: doctor sends no MCP message; a publish of a missing file never connects'

  if (Test-Path $problems) { throw "the Studio mock saw a bad call: $(Get-Content -Raw $problems)" }
} finally {
  $env:LOCALAPPDATA = $savedLocalAppData
  if ($listener) { $listener.Stop() }
  if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }
  Remove-TestWorkFolder $Tmp
}
