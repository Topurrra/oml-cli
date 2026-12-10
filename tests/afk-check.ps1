# oml afk: the end-of-session run. Checks the refusals (unknown command, no run, bad date, an idea without a title, a built
# idea without its staged file, a staged file outside the run folder or equal to the source, a drop without a reason), then
# in a temp project with a module made by oml new: plan writes .afk/<date>/evidence.json and notes.md, adds .afk/ to
# .git/info/exclude, reads browser results saved in the run folder into ranked candidates (an error ranks above a slow call,
# a slow call above a layout finding), --top says what it leaves out; idea keeps ideas (--from fills them); verify runs review,
# check --diff and test scenarios on a staged copy; report writes one HTML file in the seven parts with the install
# command as text; show and list read it; and a gated command in the usage log since the run began is named in the report.
# No Service Studio UI, nothing is installed, published or pulled: the children are oml's read commands.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$work = New-TestFolder $Tmp 'afk'
$saved = @{}; foreach ($n in 'LOCALAPPDATA') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
function Assert($Condition, $Message) { if (!$Condition) { throw "afk: $Message" } }

# One oml call in $Folder: the exit code, stdout and stdout as JSON when it parses.
function Invoke-Afk([string[]]$Arguments, [string]$Folder = $work) {
  $info = [Diagnostics.ProcessStartInfo]::new($Oml)
  foreach ($a in $Arguments) { $info.ArgumentList.Add($a) }
  $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
  $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WorkingDirectory = $Folder
  $process = [Diagnostics.Process]::Start($info)
  $process.StandardInput.Close()
  $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(300000)) { try { $process.Kill($true) } catch { }; throw "afk: oml $($Arguments -join ' ') did not end in 300 s" }
  $process.WaitForExit()
  $json = $null
  try { $json = $out.Result | ConvertFrom-Json -Depth 40 } catch { }
  [pscustomobject]@{ Exit = $process.ExitCode; Out = $out.Result; Err = $err.Result; Json = $json }
}

try {
  # 1. Help and refusals (no project needed).
  $r = Invoke-Afk @('afk', '--help')
  Assert ($r.Exit -eq 0 -and $r.Out -match 'oml afk plan' -and $r.Out -match 'oml afk report') "help: $($r.Exit) $($r.Out)"
  $r = Invoke-Afk @('afk', 'nonsense'); Assert ($r.Exit -eq 2 -and $r.Json.error -match 'Unknown afk command') "unknown command: $($r.Out)"
  $empty = New-TestFolder $work 'empty'
  $r = Invoke-Afk @('afk', 'show', '--dir', $empty); Assert ($r.Exit -eq 1 -and $r.Json.error -match 'No afk run' -and $r.Json.hint -match 'oml afk plan') "show without a run: $($r.Out)"
  $r = Invoke-Afk @('afk', 'list', '--dir', $empty); Assert ($r.Exit -eq 0 -and @($r.Json.runs).Count -eq 0 -and $r.Json.hint) "list without a run: $($r.Out)"
  $r = Invoke-Afk @('afk', 'plan', '--dir', $empty, '--date', '../x'); Assert ($r.Exit -eq 2 -and $r.Json.error -match 'not a run name') "bad date: $($r.Out)"
  $r = Invoke-Afk @('afk', 'plan', '--dir', $empty, '--bogus'); Assert ($r.Exit -eq 2 -and $r.Json.error -match 'Unknown option') "unknown option: $($r.Out)"
  $r = Invoke-Afk @('afk', 'plan', '--dir', $empty, '--hours', '0'); Assert ($r.Exit -eq 2 -and $r.Json.error -match 'above 0') "hours: $($r.Out)"
  Write-Host 'ok   afk: help and refusals'

  # 2. A project with one module. The usage log is a file of this check: its config turns usage.log on and LOCALAPPDATA is a scratch folder.
  $localApp = Join-Path $work 'localappdata'; New-Item -ItemType Directory -Force $localApp | Out-Null
  $env:LOCALAPPDATA = $localApp
  $log = Join-Path $localApp 'oml-cli\usage.jsonl'
  $p = New-TestFolder $work 'project'
  Set-TestConfig $p @{ 'usage.log' = $true }
  New-Item -ItemType Directory -Force (Join-Path $p '.git\info') | Out-Null
  & $Oml new (Join-Path $p 'Orders.oml') --name Orders --kind WebResponsive | Out-Null
  Assert ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $p 'Orders.oml'))) 'oml new made no module'
  $date = '2030-01-15'
  $run = Join-Path $p ".afk\$date"
  New-Item -ItemType Directory -Force (Join-Path $run 'browser') | Out-Null
  $page = [ordered]@{
    url = 'https://dev.example.com/Orders/Orders'; screen = 'Orders'
    errors = @('TypeError: x is undefined'); slowCalls = @('DataActionGetOrders took 4200 ms for 5000 rows')
    a11y = @('button without a name: screen readers announce only "button"'); layout = @('overflow: the page is 612 px wide in a 390 px window (horizontal scroll)')
    calls = @(@{ name = 'ActionSave'; status = 500; exception = 'Timeout expired' })
  }
  $page | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $run 'browser\page.json')
  $r = Invoke-Afk @('afk', 'plan', '--date', $date, '--hours', '1') $p
  Assert ($r.Exit -eq 0 -and $r.Json) "plan: $($r.Exit) $($r.Out) $($r.Err)"
  Assert (Test-Path (Join-Path $run 'evidence.json')) 'plan wrote no evidence.json'
  Assert (Test-Path (Join-Path $run 'notes.md')) 'plan wrote no notes.md'
  Assert ((Get-Content (Join-Path $p '.git\info\exclude') -Raw) -match '(?m)^\.afk/$') '.afk/ is not in .git/info/exclude'
  $names = @($r.Json.sources | ForEach-Object name)
  foreach ($n in 'usage', 'touched', 'modules', 'browser', 'memory', 'teamRules') { Assert ($names -contains $n) "sources lacks $n`: $names" }
  Assert (@($r.Json.modules).Count -eq 1 -and $r.Json.modules[0].name -eq 'Orders') "modules: $($r.Json.modules | ConvertTo-Json -Compress)"
  $browser = @($r.Json.candidates | Where-Object { $_.sources -contains 'browser' })
  $kinds = @($browser | ForEach-Object kind)
  foreach ($k in 'error', 'perf', 'a11y', 'layout') { Assert ($kinds -contains $k) "candidates lack a $k item: $kinds" }
  $rank = @{}; foreach ($c in $browser) { if (-not $rank.ContainsKey($c.kind)) { $rank[$c.kind] = $c.rank } }
  Assert ($rank['error'] -lt $rank['perf'] -and $rank['perf'] -lt $rank['layout']) "ranking: $($rank | ConvertTo-Json -Compress)"
  Assert ($r.Json.candidates[0].id -eq 'c1' -and $r.Json.candidates[0].score -ge $r.Json.candidates[1].score) 'candidates are not ranked by score from c1'
  Assert (@($r.Json.next).Count -ge 4) 'plan has no next steps'
  $top = Invoke-Afk @('afk', 'plan', '--date', $date, '--hours', '1', '--no-check', '--top', '1') $p
  Assert ($top.Exit -eq 0 -and @($top.Json.candidates).Count -eq 1 -and $top.Json.candidatesNote -match 'left out') "--top: $($top.Out)"
  $all = Get-Content (Join-Path $run 'evidence.json') -Raw | ConvertFrom-Json
  Assert ($all.idMax -ge 4) "evidence.json keeps no idMax after a plan that cut candidates (--top 1 must not free the ids c2..): $($all.idMax)"
  Assert (@($all.candidates).Count -ge 4) '--top cut evidence.json'
  Write-Host 'ok   afk plan: evidence.json, notes.md, git exclude, browser results ranked, --top says what it leaves out'

  # 3. Ideas.
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--date', $date) $p; Assert ($r.Exit -eq 2 -and $r.Json.error -match 'needs --title') "idea without title: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--title', 'Fast order list', '--from', 'c1', '--person', 'a clerk', '--size', 'small', '--date', $date) $p
  Assert ($r.Exit -eq 0 -and $r.Json.idea.status -eq 'candidate' -and $r.Json.idea.from -eq 'c1' -and $r.Json.idea.evidence) "idea --from: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--status', 'built', '--date', $date) $p; Assert ($r.Exit -eq 2 -and $r.Json.error -match 'staged file') "built without a staged file: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--status', 'dropped', '--date', $date) $p; Assert ($r.Exit -eq 2 -and $r.Json.error -match '--reason') "dropped without a reason: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--staged', (Join-Path $p 'Orders.oml'), '--date', $date) $p; Assert ($r.Exit -eq 2 -and $r.Json.error -match 'outside the run folder') "staged outside the run folder: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--module', ".afk\$date\Orders.1-x.oml", '--date', $date) $p; Assert ($r.Exit -eq 2) "a staged copy as the source: $($r.Out)"
  $staged = Join-Path $run 'Orders.1-fast-list.oml'
  Copy-Item (Join-Path $p 'Orders.oml') $staged
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--status', 'built', '--module', 'Orders.oml', '--staged', $staged, '--sees', 'The list opens at once', '--date', $date) $p
  Assert ($r.Exit -eq 0 -and $r.Json.idea.status -eq 'built' -and $r.Json.summary.built -eq 1 -and ($r.Json.next -join ' ') -match 'oml afk verify') "idea built: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i2', '--title', 'Skip it', '--status', 'dropped', '--reason', 'no person', '--date', $date) $p; Assert ($r.Exit -eq 0) "idea dropped: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--kind', 'weird', '--date', $date) $p; Assert ($r.Exit -eq 2 -and $r.Json.error -match 'one of') "kind: $($r.Out)"
  Write-Host 'ok   afk idea: --from, the refusals, built with a staged copy, dropped with a reason'

  # 4. Verify, notes, report.
  $r = Invoke-Afk @('afk', 'verify', '--date', $date) $p
  Assert ($r.Json -and @($r.Json.verified).Count -eq 1 -and $r.Json.verified[0].id -eq 'i1') "verify: $($r.Exit) $($r.Out) $($r.Err)"
  Assert (Test-Path (Join-Path $run 'Orders.1-fast-list.review.md')) 'verify wrote no review file'
  Assert ($r.Json.verified[0].verify.introduced -eq 0) "an identical staged copy introduced findings: $($r.Out)"
  $r = Invoke-Afk @('afk', 'note', 'Screens behind the login', '--section', 'not-looked', '--date', $date) $p; Assert ($r.Exit -eq 0) "note: $($r.Out)"
  $r = Invoke-Afk @('afk', 'report', '--date', $date) $p
  Assert ($r.Exit -eq 0 -and (Test-Path (Join-Path $run 'report.html')) -and (Test-Path (Join-Path $run 'report.json'))) "report: $($r.Out) $($r.Err)"
  $html = Get-Content (Join-Path $run 'report.html') -Raw
  foreach ($part in '1. Where things are', '2. What was built', '3. What was dropped', '4. What was verified', '5. What was not looked at', '6. Decisions for you', '7. Ideas not built') {
    Assert ($html.Contains($part)) "report lacks '$part'"
  }
  Assert ($html -match 'oml install' -and $html -match 'Screens behind the login' -and $html -match 'The list opens at once') 'report lacks the install command, the note or what a user sees'
  Assert ($html -notmatch '<script' -and $html -notmatch 'https?://[^"'' ]*\.(js|css)') 'report loads a script or a style from outside'
  $show = Invoke-Afk @('afk', 'show', '--date', $date) $p
  Assert ($show.Exit -eq 0 -and $show.Json.summary.built -eq 1 -and $show.Json.summary.dropped -eq 1 -and $show.Json.built[0].installCommand -match '^oml install ') "show: $($show.Out)"
  $list = Invoke-Afk @('afk', 'list') $p
  Assert ($list.Exit -eq 0 -and $list.Json.runs[0].date -eq $date -and $list.Json.runs[0].report -eq $true) "list: $($list.Out)"
  Write-Host 'ok   afk verify, note, report, show, list: one HTML file in seven parts, the install command as text'

  # 4b. Introduced findings are listed whole under "Not complete"; an oversize preview is named, not dropped silently.
  $ideasFile = Join-Path $run 'ideas.json'
  $ideasText = Get-Content $ideasFile -Raw
  $big = Join-Path $run 'big-preview.png'
  [IO.File]::WriteAllBytes($big, (New-Object byte[] 1600000))
  $obj = $ideasText | ConvertFrom-Json
  $i1 = $obj.ideas | Where-Object { $_.id -eq 'i1' }
  $i1.verify | Add-Member -NotePropertyName introduced -NotePropertyValue 1 -Force
  $i1.verify | Add-Member -NotePropertyName introducedFindings -NotePropertyValue @(@{ rule = 'r1'; severity = 'warning'; module = 'Orders'; element = 'Screen.List'; title = 'A new problem title'; detail = 'The whole detail text of it' }) -Force
  $i1 | Add-Member -NotePropertyName preview -NotePropertyValue $big -Force
  [IO.File]::WriteAllText($ideasFile, ($obj | ConvertTo-Json -Depth 20))
  $r = Invoke-Afk @('afk', 'report', '--date', $date) $p
  $html = Get-Content (Join-Path $run 'report.html') -Raw
  Assert ($html.Contains('A new problem title') -and $html.Contains('The whole detail text of it')) 'report lacks the introduced finding'
  Assert ($html.Contains('Preview not embedded') -and $html.Contains('big-preview.png')) "report does not say why the preview is not embedded"
  $show = Invoke-Afk @('afk', 'show', '--date', $date) $p
  Assert ((@($show.Json.built[0].incomplete) -join ' ') -match 'The whole detail text of it' -and $show.Json.built[0].preview.note -match 'not embedded') "show lacks them: $($show.Out)"
  [IO.File]::WriteAllText($ideasFile, $ideasText)
  Write-Host 'ok   afk report: introduced findings whole, an oversize preview named'

  # 5. A gated command in the usage log since the run began is named, and the report says so.
  # ConvertFrom-Json turns the ISO text into a DateTime already; parsing its culture text again would shift it by the time zone.
  $start = if ($all.startedAt -is [datetime]) { $all.startedAt.ToUniversalTime() } else { [datetime]::Parse($all.startedAt, [Globalization.CultureInfo]::InvariantCulture, 'AdjustToUniversal,AssumeUniversal') }
  $line = @{ ts = $start.AddMinutes(1).ToString('o'); cmd = 'install'; exit = 0; ms = 10 } | ConvertTo-Json -Compress
  New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
  Add-Content $log $line
  $show = Invoke-Afk @('afk', 'show', '--date', $date) $p
  Assert ($show.Json.safety.clean -eq $false -and @($show.Json.safety.gatedCommands).Count -ge 1 -and (@($show.Json.problems) -join ' ') -match 'gated') "gated command not named: $($show.Out)"
  Write-Host 'ok   afk safety: a gated command since the run began is named'

  # 6. idea --from keeps every evidence detail of its candidate, never "(+N more)" (a run of its own: the counts above stay).
  $date2 = '2030-01-20'
  $run2 = Join-Path $p ".afk\$date2"
  New-Item -ItemType Directory -Force (Join-Path $run2 'browser') | Out-Null
  @{ url = 'https://dev.example.com/Orders/Pay'; screen = 'Pay'; errors = @('TypeError: first is undefined', 'ReferenceError: second is not defined', 'RangeError: third is too long') } |
    ConvertTo-Json -Depth 4 | Set-Content (Join-Path $run2 'browser\page.json')
  $r = Invoke-Afk @('afk', 'plan', '--date', $date2, '--hours', '1', '--no-check') $p
  $three = @($r.Json.candidates | Where-Object { $_.kind -eq 'error' -and @($_.evidence).Count -eq 3 })
  Assert ($r.Exit -eq 0 -and $three.Count -eq 1) "plan with three errors on one screen: $($r.Out)"
  $r = Invoke-Afk @('afk', 'idea', 'i1', '--title', 'Pay without errors', '--from', $three[0].id, '--date', $date2) $p
  $evidence = "$($r.Json.idea.evidence)"
  Assert ($r.Exit -eq 0 -and $evidence.Contains('TypeError: first is undefined') -and $evidence.Contains('ReferenceError: second is not defined') -and $evidence.Contains('RangeError: third is too long') -and $evidence -notmatch '\(\+\d+ more\)') "idea --from cut its evidence: $($r.Out)"
  Write-Host 'ok   afk idea --from: every evidence detail of the candidate'
} finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestWorkFolder $work
}
