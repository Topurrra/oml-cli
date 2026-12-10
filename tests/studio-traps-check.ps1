param([string]$Oml, [string]$Tmp)
# oml's Service Studio MCP client on three traps, against the local mock (tests/studio-mock.ps1, scenario traps), never a
# real Service Studio: a contract 1 reference row is never taken for the module, a "blocked" omlPublish says what the user
# does, and a live read that loses the snapshot race ("OML not found: ...-in.oml") is tried once more.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'studio-traps'
function Free-Port {
  $l = [System.Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); $p = $l.LocalEndpoint.Port; $l.Stop(); $p
}
function Assert($ok, $what) { if (-not $ok) { throw $what } }
$savedLocalAppData = $env:LOCALAPPDATA
$job = $null; $tokens = @()
try {
  # A publish that succeeds writes published.json in oml studio's data folder (%LOCALAPPDATA%\oml-cli\studio): a LOCALAPPDATA of this run, never the real one.
  $env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'
  $publishRecord = Join-Path $env:LOCALAPPDATA 'oml-cli\studio\published.json'
  $ready = Join-Path $Tmp 'ready.txt'; $problems = Join-Path $Tmp 'problems.txt'; $calls = Join-Path $Tmp 'calls.txt'
  for ($attempt = 1; ; $attempt++) {
    do { $port = Free-Port; $next = $null; try { $l = [System.Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port + 1); $l.Start(); $l.Stop(); $next = $port + 1 } catch { } } while (-not $next)
    Set-Content $calls ''
    Remove-Item $ready -ErrorAction SilentlyContinue
    $job = Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-mock.ps1') -ArgumentList $port, $ready, $problems, $calls, 'traps'
    for ($i = 0; $i -lt 100 -and -not (Test-Path $ready) -and $job.State -eq 'Running'; $i++) { Start-Sleep -Milliseconds 100 }
    if (Test-Path $ready) { break }
    $why = Receive-Job $job -ErrorAction SilentlyContinue 2>&1 | Out-String
    Remove-Job $job -Force; $job = $null
    if ($attempt -ge 5) { throw "the Studio mock did not start in 5 tries: $why" }
  }
  $tokenDir = Join-Path ([IO.Path]::GetTempPath()) 'oml-cli'
  $tokens = @((Join-Path $tokenDir "studio-token-$port"), (Join-Path $tokenDir "studio-token-$($port + 1)"))
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }

  # The mock's address is outsystems.mcpServer of the project config of the folder oml runs in (warm and the usage log off).
  $runDir = Join-Path $Tmp 'run'
  function Run([int]$offset, [string[]]$a) {
    Set-TestConfig $runDir @{ 'outsystems.mcpServer' = "http://127.0.0.1:$($port + $offset)/mcp" }
    Push-Location $runDir
    try { $out = & $Oml @a 2>&1 | Out-String; $code = $LASTEXITCODE } finally { Pop-Location }
    $json = $null; try { $json = ($out -split "`n" | Where-Object { $_.TrimStart().StartsWith('{') } | Select-Object -Last 1) | ConvertFrom-Json } catch { }
    [pscustomobject]@{ Exit = $code; Out = $out; Json = $json }
  }
  function Calls([int]$offset) { @(Get-Content $calls | Where-Object { $_ -like "$offset *" } | ForEach-Object { $_.Split(' ')[1] }) }

  # 1. Contract 1 lists a loaded reference named like the open module (version 0, isOpen false) before it: publish takes
  #    the open row, so no version-0 warning; a module that is only a reference is not open.
  $r = Run 0 @('studio')
  Assert ($r.Exit -eq 0 -and @($r.Json.apps | Where-Object { $_.isReference }).Count -eq 2) "contract 1 rows with references: $($r.Out)"
  $r = Run 0 @('publish', 'Orders')
  Assert ($r.Exit -eq 0 -and $r.Json.published -eq $true -and $null -eq $r.Json.warning) "publish took the reference row (version 0 warning): $($r.Out)"
  $r = Run 0 @('publish', 'SharedTheme')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'not open' -and @(Calls 0 | Where-Object { $_ -eq 'omlPublish' }).Count -eq 1) "publish of a reference row: $($r.Out)"
  # An OutSystems module is refused by oml itself, before Service Studio is asked anything.
  $callsBefore = @(Calls 0).Count
  $r = Run 0 @('publish', 'OutSystemsUI')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'belongs to OutSystems UI' -and @(Calls 0).Count -eq $callsBefore) "publish of an OutSystems module: $($r.Out)"
  Write-Host "ok   studio traps: a contract 1 reference row is never the module"

  # 2. Contract 2: one row per open tab, no isReference; a blocked publish says what the user does, and nothing is retried.
  $r = Run 1 @('studio')
  Assert ($r.Exit -eq 0 -and @($r.Json.apps | Where-Object { -not $_.tabId -or $null -ne $_.isReference }).Count -eq 0) "contract 2 rows: $($r.Out)"
  $r = Run 1 @('publish', 'Locked')
  Assert ($r.Exit -eq 1 -and $r.Json.published -eq $false -and $r.Json.warning -match 'blocked' -and $r.Json.warning -match 'automatic merge and publish' -and $r.Json.warning -match 'Do not run the publish again') "blocked publish: $($r.Out)"
  Assert (@(Calls 1 | Where-Object { $_ -eq 'omlPublish' }).Count -eq 1) "a blocked publish was retried: $(Calls 1)"
  Write-Host "ok   studio traps: a blocked publish names the permission and is not retried"

  # 2b. Version 0 in Service Studio (a file it opened): a publish that succeeds carries no version-0 warning; one that did not
  #     keeps the note (Locked, blocked), and after 'concurrent publication' only what is new (the version 0 it showed).
  Assert ($r.Json.warning -match "has version 0 in Service Studio" ) "a failed publish of a version-0 module keeps the note: $($r.Out)"
  # A blocked publish leads with what blocked it (the version 0 is not the cause): the note comes after it.
  Assert ("$($r.Json.warning)".IndexOf('blocked the publish') -ge 0 -and "$($r.Json.warning)".IndexOf('blocked the publish') -lt "$($r.Json.warning)".IndexOf('has version 0')) "a blocked publish leads with the block, the version-0 note after it: $($r.Out)"
  $r = Run 1 @('publish', 'Fresh')
  Assert ($r.Exit -eq 0 -and $r.Json.published -eq $true -and $null -eq $r.Json.warning) "a version-0 module that published carries no warning: $($r.Out)"
  $h = Run 1 @('publish', 'Fresh', '--human'); $human = $h.Out
  Assert ($h.Exit -eq 0 -and $human -notmatch 'version 0' -and $human -notmatch 'concurrent') "the human view of a publish that succeeded shows no version-0 warning: $human"
  $record = Get-Content -LiteralPath $publishRecord -Raw | ConvertFrom-Json
  Assert ($null -ne $record.Fresh -and $null -ne $record.Orders -and $null -eq $record.Locked) "the publish that succeeded is recorded for oml studio's caches: $(Get-Content -LiteralPath $publishRecord -Raw)"
  $r = Run 1 @('publish', 'Copied')
  $w = "$($r.Json.warning)"
  Assert ($r.Exit -eq 1 -and $r.Json.published -eq $false -and $w -match "answered 'concurrent publication'" -and $w -match "showed version 0 for 'Copied'" -and $w -notmatch 'This is normal for a new module' -and ([regex]::Matches($w, 'concurrent publication')).Count -eq 1) "concurrent publication of a version-0 module: one explanation, the version 0 added: $($r.Out)"
  Write-Host "ok   studio traps: the version-0 warning only on a publish that did not succeed (none on success, short after 'concurrent publication'); a publish is recorded"

  # 3. A live read that loses the snapshot race is tried once more, on both builds.
  foreach ($offset in 0, 1) {
    $r = Run $offset @('query', 'Orders', 'Root { Name }', '--live')
    Assert ($r.Exit -eq 0 -and $r.Out -match '"Name":\s*"Orders"') "query --live after a lost snapshot race (port +$offset): $($r.Out)"
    Assert (@(Calls $offset | Where-Object { $_ -eq 'runQuery' }).Count -eq 2) "query --live did not try once more (port +$offset): $(Calls $offset)"
  }
  Write-Host "ok   studio traps: query --live tries once more after 'OML not found: ...-in.oml'"

  if (Test-Path $problems) { throw "the Studio mock saw a bad call: $(Get-Content -Raw $problems)" }
} finally {
  $env:LOCALAPPDATA = $savedLocalAppData
  if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }
  Remove-TestWorkFolder $Tmp
}
