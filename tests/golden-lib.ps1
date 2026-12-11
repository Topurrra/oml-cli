# Helpers shared by golden-check.ps1 and culture-check.ps1. Dot-source it: . (Join-Path $PSScriptRoot 'golden-lib.ps1')
# Nothing here touches the person's folders: every oml process gets its own TEMP, APPDATA and LOCALAPPDATA below the run's folder,
# no OML_* variable, and a project config (warm pool off, usage log off) in its working folder.

$script:GoldenConfig = '{ "performance.warm": false, "usage.log": false }'
# The fixture modules (tests/golden/fixtures/<name>.oml).
$script:GoldenFixtureNames = 'blank', 'a', 'a2', 'svc', 'rest', 'sql'

# One oml process: returns Exit, Out, Err (UTF-8, as printed). $EnvSet is a hashtable of variables to set, $Stdin text or $null.
# A process that runs longer than $TimeoutSec is killed (Exit -999, Err says so).
function Invoke-GoldenOml {
  param([string]$Oml, [string[]]$Arguments, [string]$Cwd, [hashtable]$EnvSet = @{}, [string]$Stdin, [int]$TimeoutSec = 120)
  $psi = [Diagnostics.ProcessStartInfo]::new($Oml)
  foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
  $psi.WorkingDirectory = $Cwd
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
  foreach ($name in @($psi.Environment.Keys)) { if ($name -like 'OML_*') { $psi.Environment.Remove($name) | Out-Null } }
  foreach ($k in $EnvSet.Keys) { if ($null -eq $EnvSet[$k]) { $psi.Environment.Remove($k) | Out-Null } else { $psi.Environment[$k] = [string]$EnvSet[$k] } }
  $p = [Diagnostics.Process]::new(); $p.StartInfo = $psi
  [void]$p.Start()
  $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
  if ($Stdin) { $p.StandardInput.Write($Stdin) }
  $p.StandardInput.Close()
  if (-not $p.WaitForExit($TimeoutSec * 1000)) {
    try { $p.Kill($true) } catch { }
    $p.WaitForExit()
    return [pscustomobject]@{ Exit = -999; Out = $out.Result; Err = $err.Result + "golden: killed after $TimeoutSec s" }
  }
  [pscustomobject]@{ Exit = $p.ExitCode; Out = $out.Result; Err = $err.Result }
}

# The project config of a working folder: warm pool off and usage log off, as in every other unit (without it a model command
# starts a warm worker that outlives the run and runs its own self-test).
function Write-GoldenConfig([string]$Folder) {
  New-Item -ItemType Directory -Force (Join-Path $Folder '.oml') | Out-Null
  Set-Content -LiteralPath (Join-Path $Folder '.oml\oml-config.json') -Value $script:GoldenConfig -Encoding utf8NoBOM
}

# The folders one run keeps its own: TEMP, TMP, APPDATA, LOCALAPPDATA below $Root. Returns the environment to give a process.
function New-GoldenEnvFolders([string]$Root) {
  $env = @{}
  foreach ($d in 'temp', 'appdata', 'localappdata') { New-Item -ItemType Directory -Force (Join-Path $Root $d) | Out-Null }
  $env['TEMP'] = Join-Path $Root 'temp'; $env['TMP'] = $env['TEMP']
  $env['APPDATA'] = Join-Path $Root 'appdata'; $env['LOCALAPPDATA'] = Join-Path $Root 'localappdata'
  $env
}

# The modules the cases use are committed (tests/golden/fixtures: blank, a = logic.json applied, a2 = a plus edits.json, svc, rest):
# a module made by oml new has a random key, and the order of some of what oml prints depends on it, so rebuilt modules would
# give a different output every run. They are rebuilt only on purpose (golden-check.ps1 -RebuildFixtures, about 10 s), for
# example after a Service Studio update, and then the goldens are re-recorded.
function Build-GoldenFixtures {
  param([string]$Oml, [string]$Tests, [string]$Dir, [hashtable]$SetupEnv)
  New-Item -ItemType Directory -Force $Dir | Out-Null
  Write-GoldenConfig $Dir
  $libPath = Join-Path $PSScriptRoot 'golden-lib.ps1'
  # The first model command of a new LOCALAPPDATA runs oml's self-test and records it (selftest-passed.txt); alone, so that no second
  # process runs it at the same time, and every later process finds the record.
  $r = Invoke-GoldenOml -Oml $Oml -Arguments @('new', (Join-Path $Dir 'blank.oml'), '--name', 'GoldBlank', '--kind', 'CrossDevice') -Cwd $Dir -EnvSet $SetupEnv
  if ($r.Exit -ne 0) { throw "golden setup: oml new blank exited $($r.Exit): $($r.Out)$($r.Err)" }
  $news = @(@('a', 'GoldA', 'CrossDevice'), @('rest', 'GoldRest', 'CrossDevice'), @('svc', 'GoldSvc', 'Service'), @('sql', 'GoldSql', 'CrossDevice'))
  $made = $news | ForEach-Object -ThrottleLimit 4 -Parallel {
    . $using:libPath
    $r = Invoke-GoldenOml -Oml $using:Oml -Arguments @('new', (Join-Path $using:Dir "$($_[0]).oml"), '--name', $_[1], '--kind', $_[2]) -Cwd $using:Dir -EnvSet $using:SetupEnv
    [pscustomobject]@{ Name = $_[0]; Exit = $r.Exit; Text = $r.Out + $r.Err }
  }
  foreach ($m in $made) { if ($m.Exit -ne 0) { throw "golden setup: oml new $($m.Name) exited $($m.Exit): $($m.Text)" } }
  $applies = @(@('a', 'logic.json'), @('rest', 'rest.json'), @('svc', 'service.json'), @('sql', 'sql.json'))
  $done = $applies | ForEach-Object -ThrottleLimit 4 -Parallel {
    . $using:libPath
    $src = Join-Path $using:Dir "$($_[0]).oml"; $staged = Join-Path $using:Dir "$($_[0]).staged.oml"
    $r = Invoke-GoldenOml -Oml $using:Oml -Arguments @('apply', $src, (Join-Path $using:Tests $_[1]), $staged) -Cwd $using:Dir -EnvSet $using:SetupEnv
    [pscustomobject]@{ Name = $_[0]; Exit = $r.Exit; Text = $r.Out + $r.Err }
  }
  foreach ($d in $done) {
    if ($d.Exit -ne 0) { throw "golden setup: oml apply $($d.Name) exited $($d.Exit): $($d.Text)" }
    Move-Item -LiteralPath (Join-Path $Dir "$($d.Name).staged.oml") (Join-Path $Dir "$($d.Name).oml") -Force
  }
  $r = Invoke-GoldenOml -Oml $Oml -Arguments @('apply', (Join-Path $Dir 'a.oml'), (Join-Path $Tests 'edits.json'), (Join-Path $Dir 'a2.oml')) -Cwd $Dir -EnvSet $SetupEnv
  if ($r.Exit -ne 0) { throw "golden setup: oml apply a2 exited $($r.Exit): $($r.Out)$($r.Err)" }
}

# The first model command of a new LOCALAPPDATA runs oml's self-test and records it (selftest-passed.txt, about 4 s); once, here, so
# that every job copies the record and no command prints the "not checked on this machine yet" line.
function Initialize-GoldenSetup {
  param([string]$Oml, [string]$Fixtures, [string]$Work, [hashtable]$SetupEnv)
  Write-GoldenConfig $Work
  $r = Invoke-GoldenOml -Oml $Oml -Arguments @('validate', (Join-Path $Fixtures 'blank.oml')) -Cwd $Work -EnvSet $SetupEnv
  if ($r.Exit -ne 0) { throw "golden setup: oml validate exited $($r.Exit): $($r.Out)$($r.Err)" }
}

# A job folder: the project (its own config), mods\ with the fixtures, out\ for what a case writes, and the redirected folders.
# Returns Path and the environment of its processes.
function New-GoldenJob {
  param([string]$Root, [string]$Name, [string]$Fixtures, [string]$SetupRoot, [hashtable]$ExtraEnv = @{})
  $job = Join-Path $Root $Name
  New-Item -ItemType Directory -Force (Join-Path $job 'mods'), (Join-Path $job 'out') | Out-Null
  Write-GoldenConfig $job
  # Fixed write times, one minute apart in the order of the names: oml reads them (`map` says which input is the newest), and
  # the copies would otherwise carry the time of the copy.
  $minute = 0
  foreach ($f in $script:GoldenFixtureNames) {
    $copy = Copy-Item -LiteralPath (Join-Path $Fixtures "$f.oml") (Join-Path $job 'mods') -PassThru
    $copy.LastWriteTimeUtc = [datetime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc).AddMinutes($minute++)
  }
  $env = New-GoldenEnvFolders (Join-Path $job 'env')
  $record = Join-Path $SetupRoot 'localappdata\oml-cli\selftest-passed.txt'
  if (Test-Path -LiteralPath $record) {
    New-Item -ItemType Directory -Force (Join-Path $env['LOCALAPPDATA'] 'oml-cli') | Out-Null
    Copy-Item -LiteralPath $record (Join-Path $env['LOCALAPPDATA'] 'oml-cli')
  }
  foreach ($k in $ExtraEnv.Keys) { $env[$k] = $ExtraEnv[$k] }
  [pscustomobject]@{ Path = $job; Env = $env }
}

# {token} to a path (forward slashes) in the job.
function Expand-GoldenTokens([string]$Text, $Job, [string]$Tests, [string]$Repo) {
  if (-not $Text) { return $Text }
  $j = $Job.Path.Replace('\', '/')
  $Text.Replace('{job}', $j).Replace('{mods}', "$j/mods").Replace('{out}', "$j/out").Replace('{tests}', $Tests.Replace('\', '/')).Replace('{repo}', $Repo.Replace('\', '/')).
    Replace('{blank}', "$j/mods/blank.oml").Replace('{a2}', "$j/mods/a2.oml").Replace('{a}', "$j/mods/a.oml").Replace('{svc}', "$j/mods/svc.oml").Replace('{sql}', "$j/mods/sql.oml").Replace('{rest}', "$j/mods/rest.oml")
}

# Splits a command line the way the cases write it: words, or "quoted words".
function Split-GoldenArgs([string]$Line) {
  @([regex]::Matches($Line, '"([^"]*)"|(\S+)') | ForEach-Object { if ($_.Groups[1].Success) { $_.Groups[1].Value } else { $_.Groups[2].Value } })
}

# A regex that matches a path whatever its separators (\, \\ as JSON writes it, /) and its case.
function New-PathRegex([string]$Path) {
  $parts = @(($Path -split '[\\/]+') | Where-Object { $_ -ne '' } | ForEach-Object { [regex]::Escape($_) })
  [regex]::new(($parts -join '(?:\\\\|\\|/)'), [Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

# The normaliser: [regex, replacement] pairs applied in order. See the rules in golden-check.ps1's header.
function New-GoldenRules {
  param([hashtable]$Paths, [string]$OmlVersion)
  $rules = [System.Collections.Generic.List[object]]::new()
  foreach ($entry in ($Paths.GetEnumerator() | Sort-Object { $_.Key.Length } -Descending)) { $rules.Add(@((New-PathRegex $entry.Key), $entry.Value)) }
  $ic = [Text.RegularExpressions.RegexOptions]::IgnoreCase
  $rules.Add(@([regex]::new('[A-Z]:(?:\\\\|\\|/)Program Files(?:\\\\|\\|/)OutSystems(?:\\\\|\\|/)Service Studio 11(?:\\\\|\\|/)Service Studio', $ic), '<SS-DIR>'))
  $rules.Add(@([regex]::new('(?<![\w.])' + [regex]::Escape($OmlVersion) + '(?![\w.])'), '<OML-VERSION>'))
  $rules.Add(@([regex]::new('(?<![\d.])11\.\d+\.\d+\.\d+(?![\d.])'), '<SS-VERSION>'))
  $rules.Add(@([regex]::new('("runtime":")[^"]*(")'), '${1}<RUNTIME>${2}'))
  $rules.Add(@([regex]::new('\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})?'), '<TIME>'))
  # The day of the run on its own (a memory record's "date"), local or UTC; other dates stay, they come from the fixtures.
  $today = @([DateTime]::Now.ToString('yyyy-MM-dd'), [DateTime]::UtcNow.ToString('yyyy-MM-dd')) | Sort-Object -Unique | ForEach-Object { [regex]::Escape($_) }
  $rules.Add(@([regex]::new('(?<![\d-])(?:' + ($today -join '|') + ')(?![\d:T])'), '<TODAY>'))
  $rules.Add(@([regex]::new('("(?:ms|seconds|elapsedSeconds)":)\d+(?:\.\d+)?'), '${1}<N>'))
  $rules.Add(@([regex]::new('("size":)\d+'), '${1}<N>'))
  $rules.Add(@([regex]::new('("sha256":")[0-9A-Fa-f]{64}(")'), '${1}<SHA256>${2}'))
  $rules.Add(@([regex]::new('(?<!\d)\d{8}[T-]\d{6}Z?(?!\d)'), '<STAMP>'))
  $rules.Add(@([regex]::new('(?i)(?<![0-9a-f])[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?![0-9a-f])'), '<GUID>'))
  $rules.Add(@([regex]::new('("key":")[A-Za-z0-9_+/\-]{22}(")'), '${1}<KEY>${2}'))
  $rules.Add(@([regex]::new('(?i)\b' + [regex]::Escape($env:COMPUTERNAME) + '\b'), '<MACHINE>'))
  $rules
}

function ConvertTo-GoldenNormal([string]$Text, $Rules) {
  if (-not $Text) { return '' }
  foreach ($r in $Rules) { $Text = $r[0].Replace($Text, $r[1]) }
  $Text
}

# JSON string (System.Text.Json, relaxed escaping: < > & ' stay as they are).
$script:GoldenJsonOptions = [Text.Json.JsonSerializerOptions]::new()
$script:GoldenJsonOptions.Encoder = [Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
function ConvertTo-JsonString([string]$Text) { [Text.Json.JsonSerializer]::Serialize([string]$Text, $script:GoldenJsonOptions) }

# Text as an array of lines (each keeps its own line ending), so a changed line is one line in a git diff.
function Split-GoldenLines([string]$Text) {
  if (-not $Text) { return @() }
  @([regex]::Matches($Text, '[^\n]*\n|[^\n]+') | ForEach-Object { $_.Value })
}

function ConvertTo-LinesJson([string]$Text, [string]$Indent) {
  $lines = @(Split-GoldenLines $Text)
  if ($lines.Count -eq 0) { return '[]' }
  "[`n" + (($lines | ForEach-Object { "$Indent  " + (ConvertTo-JsonString $_) }) -join ",`n") + "`n$Indent]"
}

# The golden file of one command: its cases as recorded.
function Write-GoldenFile {
  param([string]$Path, [string]$Command, $Cases, $Skipped)
  $sb = [Text.StringBuilder]::new()
  [void]$sb.Append("{`n  `"about`": " + (ConvertTo-JsonString "Golden outputs of oml $Command (stdout, stderr, exit code, normalised). Check: pwsh tests/golden-check.ps1. Re-record on purpose: pwsh tests/golden-check.ps1 -Update -Only $Command. The normaliser rules are in the header of tests/golden-check.ps1.") + ",`n")
  [void]$sb.Append("  `"command`": " + (ConvertTo-JsonString $Command) + ",`n")
  [void]$sb.Append("  `"cases`": [")
  $caseText = foreach ($c in $Cases) {
    $t = "`n    {`n      `"id`": " + (ConvertTo-JsonString $c.id) + ",`n      `"args`": [" + (($c.args | ForEach-Object { ConvertTo-JsonString $_ }) -join ', ') + "]"
    if ($c.stdin) { $t += ",`n      `"stdin`": " + (ConvertTo-JsonString $c.stdin) }
    if ($c.files) {
      $t += ",`n      `"files`": {" + (($c.files.PSObject.Properties | ForEach-Object { "`n        " + (ConvertTo-JsonString $_.Name) + ': ' + (ConvertTo-JsonString $_.Value) }) -join ',') + "`n      }"
    }
    if ($c.filesBase64) {
      $t += ",`n      `"filesBase64`": {" + (($c.filesBase64.PSObject.Properties | ForEach-Object { "`n        " + (ConvertTo-JsonString $_.Name) + ': ' + (ConvertTo-JsonString $_.Value) }) -join ',') + "`n      }"
    }
    $t += ",`n      `"exit`": $($c.exit),`n      `"stdout`": " + (ConvertTo-LinesJson $c.stdout '      ') + ",`n      `"stderr`": " + (ConvertTo-LinesJson $c.stderr '      ') + "`n    }"
    $t
  }
  [void]$sb.Append(($caseText -join ','))
  [void]$sb.Append("`n  ]")
  if ($Skipped -and @($Skipped).Count) {
    [void]$sb.Append(",`n  `"skipped`": [" + ((@($Skipped) | ForEach-Object { "`n    { `"what`": " + (ConvertTo-JsonString $_.what) + ', "why": ' + (ConvertTo-JsonString $_.why) + ' }' }) -join ',') + "`n  ]")
  }
  [void]$sb.Append("`n}`n")
  [IO.File]::WriteAllText($Path, $sb.ToString(), [Text.UTF8Encoding]::new($false))
}

function Read-GoldenFile([string]$Path) {
  Get-Content -LiteralPath $Path -Raw -Encoding utf8 | ConvertFrom-Json -DateKind String
}

# Where two strings first differ, with a little of both: for the message of a failed case.
function Get-GoldenDiff([string]$Expected, [string]$Actual) {
  $n = [math]::Min($Expected.Length, $Actual.Length); $i = 0
  while ($i -lt $n -and $Expected[$i] -ceq $Actual[$i]) { $i++ }
  $from = [math]::Max(0, $i - 30)
  $e = $Expected.Substring($from, [math]::Min(90, $Expected.Length - $from)); $a = $Actual.Substring($from, [math]::Min(90, $Actual.Length - $from))
  "at char $i (expected $($Expected.Length) chars, got $($Actual.Length)): expected [" + ($e -replace "`r", '\r' -replace "`n", '\n') + "] got [" + ($a -replace "`r", '\r' -replace "`n", '\n') + "]"
}

