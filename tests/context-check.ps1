# oml context and the context that rides along (2.5.0): oml context <Module> with and without a map and a memory store, the
# token budget and its LEFT OUT line, memory.recall off; the three switches (context.session, context.firstTouch,
# context.onError), each OFF by default and absolute when off (the default project changes no output and writes no marker),
# each ON adding the context once (first touch: once per module per session); the session-start hook with context.session
# on and off; the settings (config show, a budget below its minimum). Local only: a scratch map store and project folder,
# no agent started. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'context'
$saved = @{}; foreach ($n in 'LOCALAPPDATA', 'CLAUDE_SESSION_ID') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
try {
  function Require($condition, $message) { if (-not $condition) { throw "context: $message" } }
  function Run { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a 2>&1; $text = ($out | ForEach-Object { "$_" }) -join "`n"; $json = $null; try { $json = $text | ConvertFrom-Json } catch { }; [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text; Json = $json } }
  # The maps folder is oml-cli\maps below LOCALAPPDATA: one scratch profile with the map, one with no maps at all.
  $main = Join-Path $Tmp 'la-main'; $empty = Join-Path $Tmp 'la-empty'
  $env:LOCALAPPDATA = $main; $env:CLAUDE_SESSION_ID = 'session-a'   # the agent's session id (the usage log and first touch read it)
  New-Item -ItemType Directory $main, $empty | Out-Null

  # A project with two modules (blank ones are enough: the map and the module commands only need to read them).
  $proj = Join-Path $Tmp 'project'; New-Item -ItemType Directory $proj | Out-Null
  Set-TestConfig $proj   # the project's own config: warm off, usage log off (the later config set calls keep both)
  $in = Join-Path $Tmp 'in'; New-Item -ItemType Directory $in | Out-Null
  foreach ($m in 'CtxOne', 'CtxTwo') {
    & $Oml new (Join-Path $in "$m.oml") --name $m --kind CrossDevice | Out-Null
    Require (Test-Path (Join-Path $in "$m.oml")) "fixture $m"
    Copy-Item (Join-Path $in "$m.oml") $proj
  }
  Push-Location $proj
  try {
    # 1. No map and no memory: it still answers, and says what it used.
    $env:LOCALAPPDATA = $empty
    $r = Run context CtxOne
    Require ($r.Exit -eq 0 -and $r.Json.context -match 'used: no map, no memory' -and $r.Json.context -match 'no computed facts' -and $r.Json.context -match 'no memory store' -and $r.Json.context -notmatch 'LEFT OUT') "no map, no memory: $($r.Text)"
    Require ($r.Json.tokens -le 300 -and $r.Json.budget -eq 300) "default budget 300: $($r.Text)"
    $env:LOCALAPPDATA = $main
    Write-Host 'ok   context: no map and no memory still answers and says so'

    # A short record takes less space than its recovery instructions.
    $exact = Join-Path $Tmp 'exact'
    New-Item -ItemType Directory $exact | Out-Null
    Set-TestConfig $exact
    Push-Location $exact
    try {
      Require ((Run memory init --force).Exit -eq 0) 'exact fit memory init'
      Require ((Run memory add x --kind fact --module B).Exit -eq 0) 'exact fit record'
      $full = (Run context B).Json
      Require ($full.context -match 'oml map build' -and $full.context -match 'F#0 x') "full context: $full"
      $below = Run context B --budget ($full.tokens - 1)
      Require ($below.Exit -eq 0 -and $below.Json.tokens -lt $full.tokens -and $below.Json.context -match 'LEFT OUT') "one below: $($below.Text)"
      foreach ($limit in $full.tokens, ($full.tokens + 1)) {
        $fit = Run context B --budget $limit
        Require ($fit.Exit -eq 0 -and $fit.Json.context -ceq $full.context -and !$fit.Json.leftOut) "budget $limit lost guidance: $($fit.Text)"
      }
    } finally { Pop-Location }

    # 2. A map, no memory.
    $b = Run map build ctx --in $in
    Require ($b.Exit -eq 0 -and $b.Json.read -eq 2) "map build: $($b.Text)"
    $r = Run context CtxOne.oml
    Require ($r.Exit -eq 0 -and $r.Json.module -eq 'CtxOne' -and $r.Json.context -match 'used: map ctx built' -and $r.Json.context -match 'COMPUTED' -and $r.Json.context -match '- references' -and $r.Json.context -match 'no memory store') "map, no memory (a module file names the module): $($r.Text)"
    $r = Run context Nope
    Require ($r.Exit -eq 0 -and $r.Json.context -match 'module not in it' -and $r.Json.context -match "No module named 'Nope'") "a module the map lacks: $($r.Text)"
    Write-Host 'ok   context: computed facts from the map (module file or name), a module the map lacks is said'

    # A request sees the latest owner for brief and all recorded references in the context.
    $sources = Join-Path $main 'oml-cli/maps/ctx/sources'
    $extra = Join-Path $sources 'extra.json'
    try {
      foreach ($target in 'LibraryA', 'LibraryB') {
        $copy = @{
          schema = '5'; file = 'copy.oml'; mtime = [long]::MaxValue
          modules = @(@{ name = 'CtxOne'; layer = 'NewLayer' }, @{ name = $target; external = $true })
          facts = @(@{ name = 'CtxOne'; flows = @() })
          edges = @(@{ from = 'CtxOne'; to = $target }, @{ from = 'CtxOne'; to = 'CtxTwo' })
        }
        $copy | ConvertTo-Json -Depth 10 | Set-Content $extra
        $r = Run context CtxOne --project ctx
        Require ($r.Json.context -match 'NewLayer' -and $r.Json.context -match "references CtxTwo; external .*\b$target\b") "updated map: $($r.Text)"
        if ($target -eq 'LibraryB') { Require ($r.Json.context -notmatch 'LibraryA') 'stale references from a prior request' }
      }
    } finally { Remove-Item -LiteralPath $extra -ErrorAction SilentlyContinue }

    # 3. A map and a memory store: remembered records, traps first, ids kept.
    Require ((Run memory init).Exit -eq 0) 'memory init'
    $null = Run memory add 'Inspect of a missing module file fails with a path error' --kind trap --elements Missing --why 'the file is not there'
    $null = Run memory add 'CtxOne is a scratch module for the tests' --kind fact --module CtxOne
    $null = Run memory add 'Use the Sonnet model for chat' --kind decision --module CtxOne --why 'cost'
    $null = Run memory add 'Another module only' --kind fact --module CtxTwo
    $r = Run context CtxOne --task 'which model for chat'
    $ctx = $r.Json.context
    Require ($r.Exit -eq 0 -and $ctx -match 'REMEMBERED' -and $ctx -match 'T#0 Inspect of a missing module' -and $ctx -match 'D#2 Use the Sonnet model' -and $ctx -match 'F#1 CtxOne is a scratch' -and $ctx -notmatch 'Another module only' -and $ctx -match 'memory 4 live records' -and $ctx -notmatch 'LEFT OUT') "map and memory: $($r.Text)"
    Require ($ctx.IndexOf('COMPUTED') -lt $ctx.IndexOf('REMEMBERED') -and $ctx.IndexOf('T#0') -lt $ctx.IndexOf('D#2')) "computed before remembered, traps first: $ctx"
    Write-Host 'ok   context: computed and remembered facts of one module, trap first, record ids kept, other modules left alone'

    # 4. The budget: a small one leaves lines out and names them; the header and the LEFT OUT line are always there.
    1..8 | ForEach-Object { $null = Run memory add "Filler fact number $_ about CtxOne that takes some room in the pack of this module" --kind fact --module CtxOne }
    $r = Run context CtxOne --budget 120
    $ctx = $r.Json.context
    Require ($r.Exit -eq 0 -and $r.Json.tokens -le 120 -and $ctx -match 'LEFT OUT \(budget 120\)' -and ($ctx -split "`n" | Where-Object { $_ -match '^LEFT OUT' }).Count -eq 1) "budget 120: $($r.Text)"
    $shown = [regex]::Matches($ctx, '(?m)^- [A-Z]#(\d+) ') | ForEach-Object { $_.Groups[1].Value }
    $leftLine = ($ctx -split "`n" | Where-Object { $_ -match '^LEFT OUT' })
    $omitted = @($r.Json.leftOut | Where-Object { $_ -match '^#' })
    $expanded = foreach ($range in [regex]::Matches($leftLine, '#(\d+)(?:\.\.#(\d+))?')) {
      if ($range.Groups[2].Success) {
        [int]$range.Groups[1].Value..[int]$range.Groups[2].Value | ForEach-Object { "#$_" }
      } else { $range.Value }
    }
    Require ($leftLine -match '#11\.\.#4' -and ($expanded -join ' ') -eq ($omitted -join ' ')) "ranges must preserve gaps and order: $($r.Text)"
    foreach ($id in (0..11 | Where-Object { $_ -ne 3 })) { Require (($shown -contains "$id") -xor ($omitted -contains "#$id")) "record #$id must be shown or omitted exactly once: $ctx" }
    Require ($leftLine -match 'oml memory show <id>') "LEFT OUT names the command to get the records: $leftLine"
    $big = Run context CtxOne --budget 2000
    Require ($big.Json.context -notmatch 'LEFT OUT' -and $big.Json.context -match 'F#11 ') "a large budget leaves nothing out: $($big.Text)"
    $tiny = Run context CtxOne --budget 50
    Require ($tiny.Exit -eq 0 -and $tiny.Json.over -and $tiny.Json.context -match 'LEFT OUT') "a budget the header cannot meet is flagged, never cut silently: $($tiny.Text)"
    $bad = Run context CtxOne --budget 10
    Require ($bad.Exit -eq 2 -and $bad.Json.error -match '50 to 8000') "--budget 10: $($bad.Text)"
    Write-Host 'ok   context: the budget is kept, every record is shown or named in the one LEFT OUT line, too small a budget is flagged'

    # 5. memory.recall off: no record is read, by any route.
    $null = Run config set author tester   # a profile file
    $null = Run config set memory.recall off
    $r = Run context CtxOne
    Require ($r.Exit -eq 0 -and $r.Json.context -match 'memory.recall is off' -and $r.Json.context -notmatch 'Sonnet' -and $r.Json.context -match 'COMPUTED') "memory.recall off: $($r.Text)"
    $null = Run config set memory.recall on

    # 6. The settings: defaults off, a budget has a minimum, the budget setting is the default size.
    $show = Run config show
    foreach ($k in 'context.session', 'context.firstTouch', 'context.onError') { Require ($show.Text -match [regex]::Escape($k)) "config show lists $k" }
    $r = Run config set context.budget 20
    Require ($r.Exit -ne 0 -and $r.Text -match 'context.budget') "a budget of 20 is refused: $($r.Text)"
    $null = Run config set context.budget 90
    $r = Run context CtxOne
    Require ($r.Json.budget -eq 90 -and $r.Json.tokens -le 90) "context.budget 90 is the default size: $($r.Text)"
    $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'context.budget', '300')   # a larger budget loosens a guard: a person sets it
    Write-Host 'ok   context: memory.recall off gives no record; the settings are listed, a budget below 50 is refused, context.budget is the default size'

    # 7. All switches off (the default): nothing is added, no marker, the session hook adds no project line, --session is refused.
    $marker = Join-Path $proj '.oml\context-session.json'
    $settings = (Run config show).Json.settings
    foreach ($k in 'context.session', 'context.firstTouch', 'context.onError') { $s = $settings | Where-Object { $_.key -eq $k }; Require ($s.value -eq 'false') "$k is not off by default: $($s | ConvertTo-Json -Compress)" }
    Require (($settings | Where-Object { $_.key -eq 'context.budget' }).value -eq '300') 'context.budget default is not 300'
    $r = Run inspect CtxOne.oml --header
    Require ($r.Exit -eq 0 -and $null -ne $r.Json -and $null -eq $r.Json.context) "default config: a module command carries a context field: $($r.Text.Substring(0, [Math]::Min(300, $r.Text.Length)))"
    $r = Run inspect Missing.oml
    Require ($r.Exit -ne 0 -and $r.Text -notmatch 'oml context \(') "default config: a failed command carries traps: $($r.Text)"
    Require (-not (Test-Path $marker)) 'default config: a session marker was written'
    function Hook($verb, $payload) { $out = (($payload | ConvertTo-Json -Compress) | & $Oml hooks $verb 2>$null) -join ''; @{ Exit = $LASTEXITCODE; Out = $out } }
    $x = Hook 'session' @{ hook_event_name = 'SessionStart'; cwd = $proj }
    Require ($x.Exit -eq 0 -and $x.Out -notmatch 'oml project context' -and $x.Out -match 'additionalContext') "default config: the session hook added a project line (or lost the profile): $($x.Out)"
    $r = Run context --session
    Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'context.session' -and $r.Json.error -match 'off' -and $r.Json.error -match 'by default') "oml context --session with the switch off: $($r.Text)"
    Write-Host 'ok   context: default config: no output changes, no marker, no project line in the session hook, --session refused with the reason'

    # 8. context.session on: one project line after the profile, within the budget; off again: gone.
    $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'context.session', 'on')
    $x = Hook 'session' @{ hook_event_name = 'SessionStart'; cwd = $proj }
    $text = ($x.Out | ConvertFrom-Json).additionalContext
    Require ($x.Exit -eq 0 -and $text -match 'oml project context' -and $text -match 'CtxOne' -and $text -match 'CtxTwo' -and $text.IndexOf('oml project profile') -ge 0 -and $text.IndexOf('oml project profile') -lt $text.IndexOf('oml project context') -and $text -match 'T#0') "context.session on: $($x.Out)"
    $line = $text.Substring($text.IndexOf('oml project context'))
    Require ((($line.Length + 3) / 4) -le 300) "the project line is over its 300 tokens: $line"
    $r = Run context --session
    Require ($r.Exit -eq 0 -and $r.Json.scope -eq 'project' -and $r.Json.context -match 'CtxOne') "oml context --session with the switch on: $($r.Text)"
    $null = Run config set context.budget 60
    $r = Run context --session
    Require ($r.Json.context -match 'LEFT OUT \(budget 60\)') "a small project line names what it left out: $($r.Text)"
    $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'context.budget', '300')   # a larger budget loosens a guard: a person sets it
    $null = Run config set context.session off
    Require ((Hook 'session' @{ hook_event_name = 'SessionStart'; cwd = $proj }).Out -notmatch 'oml project context') 'context.session off again still adds the line'
    Write-Host 'ok   context: context.session adds one project line after the profile within its budget; off again it is gone'

    # 9. context.firstTouch on: the first command on a module in a session carries the pack, once per module per session.
    $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'context.firstTouch', 'on')
    $r = Run inspect CtxOne.oml --header
    Require ($r.Exit -eq 0 -and $r.Json.path -and $r.Json.context -match '^oml context CtxOne' -and $r.Json.context -match 'T#0') "first touch of CtxOne: $($r.Text.Substring(0, [Math]::Min(400, $r.Text.Length)))"
    $r = Run inspect CtxOne.oml --header
    Require ($null -eq $r.Json.context) "second touch of CtxOne in the same session carries a context field again: $($r.Text.Substring(0, [Math]::Min(300, $r.Text.Length)))"
    $r = Run describe CtxOne.oml
    Require ($null -eq $r.Json.context) 'another command on the same module in the same session carries context again'
    $r = Run inspect CtxTwo.oml --header
    Require ($r.Json.context -match '^oml context CtxTwo') "first touch of CtxTwo: $($r.Text.Substring(0, [Math]::Min(300, $r.Text.Length)))"
    $r = Run inspect CtxTwo.oml --header
    Require ($null -eq $r.Json.context) 'second touch of CtxTwo'
    $env:CLAUDE_SESSION_ID = 'session-b'
    $r = Run inspect CtxOne.oml --header
    Require ($r.Json.context -match '^oml context CtxOne') 'a new session gets the first touch again'
    $r = Run inspect CtxOne.oml --header --help
    Require ($null -eq $r.Json.context) '--help carries context'
    Require ((Test-Path $marker) -and (Get-Content $marker -Raw | ConvertFrom-Json).modules.Count -eq 1) 'the marker holds the modules of the current session only'
    # onError is still off: a failed command carries the first-touch pack of its module (once), never the failure traps.
    $r = Run inspect Missing.oml
    Require ($r.Exit -ne 0 -and $r.Json.context -match '^oml context Missing' -and $r.Text -notmatch 'this command failed') "firstTouch only: a failed command: $($r.Text)"
    $r = Run inspect Missing.oml
    Require ($r.Exit -ne 0 -and $null -eq $r.Json.context) "firstTouch only: the second failure of the same module carries context again: $($r.Text)"
    $null = Run config set context.firstTouch off
    $env:CLAUDE_SESSION_ID = 'session-c'
    $r = Run inspect CtxOne.oml --header
    Require ($null -eq $r.Json.context) 'context.firstTouch off again still adds context'
    Write-Host 'ok   context: context.firstTouch adds the pack once per module per session, a new session again, nothing with it off'

    # 10. context.onError on (firstTouch off): a failed command carries its traps, a successful one nothing.
    Remove-Item $marker -Force -ErrorAction SilentlyContinue
    $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'context.onError', 'on')
    $r = Run inspect CtxOne.oml --header
    Require ($r.Exit -eq 0 -and $null -eq $r.Json.context -and -not (Test-Path $marker)) "onError only: a successful command changed: $($r.Text.Substring(0, [Math]::Min(300, $r.Text.Length)))"
    $r = Run inspect Missing.oml
    Require ($r.Exit -ne 0 -and $r.Json.error -and $r.Json.context -match 'this command failed' -and $r.Json.context -match 'T#0 Inspect of a missing module') "onError: a failed command carries its trap: $($r.Text)"
    Require ($r.Json.context -notmatch 'F#1|D#2') 'onError carries only traps'
    $null = Run config set memory.recall off
    $r = Run inspect Missing.oml
    Require ($r.Exit -ne 0 -and $null -eq $r.Json.context) "onError with memory.recall off still reads the traps: $($r.Text)"
    $null = Run config set memory.recall on
    $null = Run config set context.onError off
    $r = Run inspect Missing.oml
    Require ($r.Exit -ne 0 -and $null -eq $r.Json.context) 'context.onError off again still adds traps'
    Write-Host 'ok   context: context.onError adds the matching traps to a failed command only, not with memory.recall off, nothing when off'
  } finally { Pop-Location }
} finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestWorkFolder $Tmp
}
