# oml config made comfortable: work-style presets (list, apply, current, --dry-run, a refused name), the plain summary that
# starts `oml config`, and the code.* settings that reach .oml/codemode/config.json (.oml/codemode.json still wins).
# Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'config'
$savedLog = $env:OML_LOG
try {
  function Require($condition, $message) { if (-not $condition) { throw "config: $message" } }
  $env:OML_LOG = '0'
  function Fresh([string]$name) { $d = Join-Path $Tmp $name; New-Item -ItemType Directory -Force (Join-Path $d '.oml') | Out-Null; '{}' | Set-Content (Join-Path $d '.oml\oml-config.json') -Encoding utf8NoBOM; $d }
  function Run([string]$dir, [string[]]$a) {
    $all = & $Oml @a --dir $dir 2>&1; $exit = $LASTEXITCODE
    $o = (@($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Out-String)
    $e = (@($all | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }) | Out-String)
    [pscustomobject]@{ Exit = $exit; Text = $o + $e; Json = try { $o | ConvertFrom-Json } catch { $null } }
  }

  # 1. The list: four presets with name, title, summary and set; every preset names the same keys; current is careful for {}.
  $p1 = Fresh 'p1'
  $r = Run $p1 @('config', 'presets')
  Require ($r.Exit -eq 0 -and (@($r.Json.presets.name) -join ',') -eq 'careful,solo,devfast,readonly') "presets: $($r.Text)"
  Require ($r.Json.current -eq 'careful') "current of an empty project: $($r.Json.current)"
  foreach ($p in $r.Json.presets) {
    Require ($p.title -and $p.summary -and @($p.set.PSObject.Properties).Count -eq 9) "preset $($p.name) shape"
    Require (-not (@($p.set.PSObject.Properties.Name) -match '^(ui|checks)\.|^author$')) "preset $($p.name) touches ui, checks or author"
  }
  $keys = @($r.Json.presets[0].set.PSObject.Properties.Name)
  Require (@($r.Json.presets | Where-Object { (@($_.set.PSObject.Properties.Name) -join ',') -ne ($keys -join ',') }).Count -eq 0) 'every preset names the same keys'
  Write-Host 'ok   config: presets list'

  # 2. Each preset applied to a fresh project: the keys in the file, current = it, other settings untouched.
  foreach ($name in 'solo', 'devfast', 'readonly', 'careful') {
    $d = Fresh "apply-$name"
    & $Oml config set author "Test Author" --dir $d | Out-Null
    & $Oml config set ui.targets desktop --dir $d | Out-Null
    # solo and devfast lower an approval (autoApprove.*): a person applies them; the same preset an agent runs afterwards changes nothing.
    if ($name -in 'solo', 'devfast') {
      $pp = Invoke-OmlAsPerson $Oml @('config', 'preset', $name, '--dir', $d)
      Require ($pp.Exit -eq 0) "a person applies preset $name : exit $($pp.Exit) $($pp.Error)"
    }
    $r = Run $d @('config', 'preset', $name)
    Require ($r.Exit -eq 0 -and $r.Json.preset -eq $name -and @($r.Json.locked).Count -eq 0) "preset $name : $($r.Text)"
    Require (@($r.Json.set.PSObject.Properties).Count + @($r.Json.unchanged).Count -eq 9) "preset $name set + unchanged: $($r.Text)"
    $cur = Run $d @('config', 'presets')
    Require ($cur.Json.current -eq $name) "current after $name is '$($cur.Json.current)'"
    $file = Get-Content (Join-Path $d '.oml\oml-config.json') -Raw | ConvertFrom-Json
    Require ($file.author -eq 'Test Author' -and ($file.ui.targets -join ',') -eq 'desktop') "preset $name left author or ui.targets alone"
    $want = $cur.Json.presets | Where-Object { $_.name -eq $name }
    foreach ($kv in $want.set.PSObject.Properties) {
      $group, $leaf = $kv.Name -split '\.', 2
      Require ([string]($file.$group.$leaf).ToString().ToLower() -eq $kv.Value) "preset $name : $($kv.Name) is $($file.$group.$leaf), expected $($kv.Value)"
    }
  }
  # Once more: nothing changes.
  $r = Run (Join-Path $Tmp 'apply-careful') @('config', 'preset', 'careful')
  Require (@($r.Json.set.PSObject.Properties).Count -eq 0 -and @($r.Json.unchanged).Count -eq 9) "same preset twice: $($r.Text)"
  # One key changed by hand: no preset is current.
  $d = Join-Path $Tmp 'apply-solo'; $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'autoApprove.publish', 'on', '--dir', $d)
  Require ((Run $d @('config', 'presets')).Json.current -eq $null) 'a hand-changed key leaves no current preset'
  Write-Host 'ok   config: each preset applies and is current; other settings untouched'

  # 3. --dry-run writes nothing, not even the file; it still names what would change.
  $dry = Join-Path $Tmp 'dry'; New-Item -ItemType Directory -Force $dry | Out-Null
  $r = Run $dry @('config', 'preset', 'devfast', '--dry-run')
  Require ($r.Exit -eq 0 -and $r.Json.set.'autoApprove.publish' -eq 'true' -and -not (Test-Path (Join-Path $dry '.oml'))) "dry run: $($r.Text)"
  $d = Fresh 'dry2'; $before = Get-Content (Join-Path $d '.oml\oml-config.json') -Raw
  Run $d @('config', 'preset', 'readonly', '--dry-run') | Out-Null
  Require ((Get-Content (Join-Path $d '.oml\oml-config.json') -Raw) -eq $before) 'dry run changed the file'
  Write-Host 'ok   config: --dry-run writes nothing'

  # 4. An unknown name exits 2 and lists the names; no name exits 2.
  $r = Run $p1 @('config', 'preset', 'nope')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'careful, solo, devfast, readonly') "unknown preset: $($r.Text)"
  $r = Run $p1 @('config', 'preset')
  Require ($r.Exit -eq 2) "preset without a name: exit $($r.Exit)"
  Write-Host 'ok   config: unknown preset refused'

  # 5. The summary: four lines first, the profile after; careful and solo differ in apply and install.
  $c = Fresh 'sum'
  & $Oml config preset careful --dir $c | Out-Null
  $careful = (Run $c @('config')).Json
  Require (@($careful.summary).Count -eq 4 -and $careful.PSObject.Properties.Name[0] -eq 'summary' -and @($careful.profile).Count -ge 1) "summary shape: $($careful | ConvertTo-Json -Compress)"
  Require ($careful.summary[0] -match 'staged copy' -and $careful.summary[1] -match 'ask first' -and $careful.summary[2] -match 'Publish: ask first') "careful summary: $($careful.summary -join ' | ')"
  $null = Invoke-OmlAsPerson $Oml @('config', 'preset', 'solo', '--dir', $c)
  $solo = (Run $c @('config')).Json
  Require ($solo.summary[0] -match 'module itself after a backup' -and $solo.summary[1] -match 'no question' -and $solo.summary[2] -match 'Publish: ask first') "solo summary: $($solo.summary -join ' | ')"
  $null = Invoke-OmlAsPerson $Oml @('config', 'preset', 'devfast', '--dir', $c)
  Require (((Run $c @('config')).Json.summary[2]) -match 'Publish: no question .*References: no question') 'devfast summary'
  & $Oml config preset readonly --dir $c | Out-Null
  $ro = (Run $c @('config')).Json
  Require ($ro.summary[0] -match 'ask before each apply' -and $ro.summary[1] -match 'the user''s step' -and $ro.summary[2] -match 'Publish: the user''s step') "readonly summary: $($ro.summary -join ' | ')"
  Write-Host 'ok   config: the summary follows the profile'

  # 6. code.* settings: set and warn; they reach .oml/codemode/config.json; .oml/codemode.json wins.
  # requireTerminal off loosens approval: only a person does it (the agent's refusal is tested in section 8).
  $set = Invoke-OmlAsPerson $Oml @('config', 'set', 'code.requireTerminal', 'off', '--dir', $c)
  Require ($set.Exit -eq 0 -and -not (Get-Content (Join-Path $c '.oml\oml-config.json') -Raw | ConvertFrom-Json).code.requireTerminal) "a person turned requireTerminal off: exit $($set.Exit) $($set.Error)"
  Require ((Run $c @('config', 'set', 'code.maxResultChars', '0')).Exit -eq 0) 'maxResultChars 0 (the whole result) is accepted'
  $set = Run $c @('config', 'set', 'code.maxResultChars', '5000')
  Require ($set.Exit -eq 0 -and -not $set.Json.warning) 'maxResultChars set'
  Require ((Run $c @('config', 'set', 'code.maxResultChars', '-1')).Exit -eq 2) 'maxResultChars below 0 is refused'
  Run $c @('config', 'set', 'code.maxValueBytes', '3000000') | Out-Null
  $shown = (Run $c @('config', 'show')).Json.settings | Where-Object { $_.key -like 'code.*' }
  Require (@($shown).Count -eq 5) 'config show lists the code.* keys (use, maxResultChars, maxValueBytes, requireTerminal, daemon)'
  $python = $null
  foreach ($cand in @(@('py', '-3'), @('python'), @('python3'))) {
    try { $exe = $cand[0]; $rest = @($cand | Select-Object -Skip 1); $a = & $exe @rest -I -c "import sys; print(sys.version_info >= (3, 9))" 2>$null; if ($LASTEXITCODE -eq 0 -and $a -eq 'True') { $python = $exe; break } } catch { }
  }
  if (-not $python -and -not $env:OML_PYTHON) { Write-Host 'skip config: no Python 3.9 or newer, so the code.* keys were not followed into .oml/codemode/config.json' }
  else {
    Push-Location $c
    try {
      $j = (& $Oml code config --json | Out-String) | ConvertFrom-Json
      Require ($j.limits.max_result_chars -eq 5000 -and $j.limits.max_value_bytes -eq 3000000 -and $j.approval.require_terminal -eq $false) "code.* in the generated config: $($j.limits | ConvertTo-Json -Compress) $($j.approval | ConvertTo-Json -Compress)"
      $written = Get-Content (Join-Path $c '.oml\codemode\config.json') -Raw | ConvertFrom-Json
      Require ($written.limits.max_result_chars -eq 5000 -and $written.approval.require_terminal -eq $false) 'generated file'
      # .oml/codemode.json wins over oml config.
      '{"limits": {"max_result_chars": 700}, "approval": {"require_terminal": true}}' | Set-Content (Join-Path $c '.oml\codemode.json') -Encoding utf8NoBOM
      $j = (& $Oml code config --json | Out-String) | ConvertFrom-Json
      Require ($j.limits.max_result_chars -eq 700 -and $j.limits.max_value_bytes -eq 3000000 -and $j.approval.require_terminal -eq $true) "codemode.json wins: $($j.limits | ConvertTo-Json -Compress)"
      # A profile made before 2.2.2 pins oml's old default 24000 (oml create writes every setting): it is read as today's
      # 0, the whole result, and oml config says why.
      Remove-Item (Join-Path $c '.oml\codemode.json')
      Require ((Run $c @('config', 'set', 'code.maxResultChars', '24000')).Exit -eq 0) 'maxResultChars 24000 written'
      $j = (& $Oml code config --json | Out-String) | ConvertFrom-Json
      Require ($j.limits.max_result_chars -eq 3000000) "the old default 24000 is read as the whole result: $($j.limits | ConvertTo-Json -Compress)"
      $cfg = Run $c @('config')
      Require ($cfg.Text -match "24000 was oml's old default") "oml config names the old default: $($cfg.Text)"
    } finally { Pop-Location }
  }
  Write-Host 'ok   config: code.* keys reach the code mode config, and .oml/codemode.json wins'

  # An option the subcommand does not take is refused with exit 2 and the valid options, and nothing is written.
  $u = Fresh 'unknown'
  $before = Get-Content (Join-Path $u '.oml\oml-config.json') -Raw
  foreach ($bad in @(@('config', 'set', 'context.onError', 'on', '--dry-run'), @('config', 'set', 'context.onError', 'on', '--bogus'), @('config', 'show', '--bogus'), @('config', 'init', '--dry-run'), @('config', 'preset', 'solo', '--bogus'), @('config', '--bogus'))) {
    $r = Run $u $bad
    Require ($r.Exit -eq 2 -and $r.Text -match 'Unknown option' -and $r.Text -match '--dir' -and $r.Text -match 'Valid options') "unknown option in '$($bad -join ' ')': exit $($r.Exit) $($r.Text)"
  }
  Require ((Get-Content (Join-Path $u '.oml\oml-config.json') -Raw) -ceq $before) 'a refused option wrote to the config'
  Require ((Run $u @('config', 'preset', 'solo', '--dry-run')).Exit -eq 0) '--dry-run is still valid for preset'
  Write-Host 'ok   config: unknown options refused with exit 2, nothing written'
  # docs.folders: a list of folders (not a fixed set of choices): several words are several folders, the file holds an array, a
  # path with a comma stays one folder, "" clears, show and the example name it.
  $f = Fresh 'folders'
  $r = Run $f @('config', 'set', 'docs.folders', 'notes one', 'C:/a,b/vault')
  Require ($r.Exit -eq 0) "set docs.folders: $($r.Text)"
  $saved = (Get-Content (Join-Path $f '.oml\oml-config.json') -Raw | ConvertFrom-Json).docs.folders
  Require (@($saved).Count -eq 2 -and $saved[0] -eq 'notes one' -and $saved[1] -eq 'C:/a,b/vault') "docs.folders in the file: $($saved -join ' | ')"
  $r = Run $f @('config', 'show')
  Require (@($r.Json.settings | Where-Object { $_.key -eq 'docs.folders' -and $_.source -eq 'project' }).Count -eq 1) "config show docs.folders: $($r.Text)"
  Require ((Run $f @('config', 'set', 'docs.folders', '""')).Exit -eq 0 -and @((Get-Content (Join-Path $f '.oml\oml-config.json') -Raw | ConvertFrom-Json).docs.folders).Count -eq 0) 'docs.folders "" clears the list'
  $example = (& $Oml config example) -join "`n"
  Require ($example -match '"folders": \[\]') 'config example has no docs.folders'
  Require (((Get-Content (Join-Path $PSScriptRoot '..\docs\oml-config.example.jsonc') -Raw) -replace "`r`n", "`n").TrimEnd() -ceq $example.TrimEnd()) 'docs/oml-config.example.jsonc is not oml config example'
  Write-Host 'ok   config: docs.folders is a list of folders, written as an array, cleared with "", in show and in the example'

  # 8. Settings that loosen safety (ProjectConfig.Guarded) need a person at a terminal. The agent is this script's pipe (stdout
  #    redirected), the person is oml in a hidden console of its own (Invoke-OmlAsPerson, as tests/studio-permit-check.ps1 plays
  #    it). An agent gets exit 2, the command for the person and nothing written; everyday keys and turning a guard ON stay open.
  $g = Fresh 'guarded'
  $cfg = Join-Path $g '.oml\oml-config.json'
  $before = Get-Content $cfg -Raw
  foreach ($loosen in @(@('code.requireTerminal', 'off'), @('autoApprove.install', 'on'), @('autoApprove.deletes', 'on'), @('ask.testing', 'off'), @('hooks.bigDocs', 'off'), @('context.session', 'on'), @('context.onError', 'on'), @('context.budget', '4000'))) {
    $r = Run $g @('config', 'set', $loosen[0], $loosen[1])
    Require ($r.Exit -eq 2 -and $r.Json.error -match 'only a person at a terminal' -and $r.Json.error -match [regex]::Escape("oml config set $($loosen[0]) $($loosen[1])")) "agent loosening $($loosen -join ' '): exit $($r.Exit) $($r.Text)"
    Require ((Get-Content $cfg -Raw) -ceq $before) "a refused $($loosen[0]) wrote the file"
  }
  # A preset that lowers an approval is refused as a whole (careful keeps everything and is allowed).
  foreach ($name in 'solo', 'devfast') {
    $r = Run $g @('config', 'preset', $name)
    Require ($r.Exit -eq 2 -and $r.Json.error -match 'autoApprove\.install' -and (Get-Content $cfg -Raw) -ceq $before) "agent preset $name : exit $($r.Exit) $($r.Text)"
  }
  Require ((Run $g @('config', 'preset', 'solo', '--dry-run')).Exit -eq 0) 'a dry run of solo is only a preview, allowed for an agent'
  Require ((Run $g @('config', 'preset', 'careful')).Exit -eq 0 -and (Run $g @('config', 'preset', 'readonly')).Exit -eq 0) 'presets that keep or tighten are allowed for an agent'
  # Everyday keys stay open to an agent.
  foreach ($everyday in @(@('author', 'Agent Name'), @('ui.targets', 'desktop'), @('docs.folders', 'notes'), @('checks.browser', 'off'), @('memory.recall', 'off'), @('output.color', 'never'))) {
    $r = Run $g @('config', 'set', $everyday[0], $everyday[1])
    Require ($r.Exit -eq 0) "agent set everyday key $($everyday -join ' '): exit $($r.Exit) $($r.Text)"
  }
  # A person turns the guards off; an agent turns them ON again, and may set a smaller context budget.
  foreach ($loosen in @(@('code.requireTerminal', 'off'), @('autoApprove.install', 'on'), @('hooks.bigDocs', 'off'), @('context.session', 'on'), @('context.budget', '4000'))) {
    $pp = Invoke-OmlAsPerson $Oml @('config', 'set', $loosen[0], $loosen[1], '--dir', $g)
    Require ($pp.Exit -eq 0) "a person set $($loosen -join ' '): exit $($pp.Exit) $($pp.Error)"
  }
  $file = Get-Content $cfg -Raw | ConvertFrom-Json
  Require ($file.code.requireTerminal -eq $false -and $file.autoApprove.install -eq $true -and $file.hooks.bigDocs -eq $false -and $file.context.session -eq $true -and $file.context.budget -eq 4000) "the person's changes: $($file | ConvertTo-Json -Compress -Depth 5)"
  foreach ($tighten in @(@('code.requireTerminal', 'on'), @('autoApprove.install', 'off'), @('hooks.bigDocs', 'on'), @('context.session', 'off'), @('context.budget', '300'))) {
    $r = Run $g @('config', 'set', $tighten[0], $tighten[1])
    Require ($r.Exit -eq 0) "agent turning a guard on $($tighten -join ' '): exit $($r.Exit) $($r.Text)"
  }
  $file = Get-Content $cfg -Raw | ConvertFrom-Json
  Require ($file.code.requireTerminal -eq $true -and $file.autoApprove.install -eq $false -and $file.hooks.bigDocs -eq $true -and $file.context.session -eq $false) 'the agent turned the guards back on'
  # Not an agent's only by the variable: OML_ASK=1 and an agent variable around a console do not make a person.
  $env:OML_ASK = '1'; $r = Run $g @('config', 'set', 'autoApprove.publish', 'on'); $env:OML_ASK = $null
  Require ($r.Exit -eq 2) "OML_ASK=1 does not make a person: exit $($r.Exit) $($r.Text)"
  # --global too: the command for the person carries it, and the global file is not written.
  $globalSaved = $env:OML_GLOBAL_CONFIG; $env:OML_GLOBAL_CONFIG = Join-Path $Tmp 'global-guard.json'
  try {
    $r = Run $g @('config', 'set', 'autoApprove.publish', 'on', '--global')
    Require ($r.Exit -eq 2 -and $r.Json.error -match '--global' -and -not (Test-Path $env:OML_GLOBAL_CONFIG)) "agent loosening in the global config: $($r.Text)"
  } finally { $env:OML_GLOBAL_CONFIG = $globalSaved }
  Write-Host 'ok   config: an agent cannot loosen a guarded key (exit 2, command for the person, nothing written); a person can; everyday keys and turning a guard on stay open'
} finally { $env:OML_LOG = $savedLog }
