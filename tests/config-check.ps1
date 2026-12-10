# oml config made comfortable: work-style presets (list, apply, current, --dry-run, a refused name), the plain summary that
# starts `oml config`, and the code.* settings that reach .oml/codemode/config.json (.oml/codemode.json still wins).
# Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'config'
try {
  function Require($condition, $message) { if (-not $condition) { throw "config: $message" } }
  function Fresh([string]$name) { $d = Join-Path $Tmp $name; New-Item -ItemType Directory -Force (Join-Path $d '.oml') | Out-Null; '{ "performance.warm": false, "usage.log": false }' | Set-Content (Join-Path $d '.oml\oml-config.json') -Encoding utf8NoBOM; $d }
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

  # 5b. apply.allowPublic (off by default) and testing.dataHosts (a list of DEV hosts): both loosen, so only a person sets them.
  $shown = (Run $c @('config', 'show')).Json.settings
  $ap = $shown | Where-Object key -eq 'apply.allowPublic'; $dh = $shown | Where-Object key -eq 'testing.dataHosts'
  Require ($ap -and "$($ap.value)" -eq 'false' -and $dh -and -not $dh.value) "apply.allowPublic is off and testing.dataHosts is empty by default: $($ap | ConvertTo-Json -Compress) $($dh | ConvertTo-Json -Compress)"
  foreach ($pair in @(@('apply.allowPublic', 'on'), @('testing.dataHosts', 'dev.example.com'))) {
    $agent = Run $c @('config', 'set', $pair[0], $pair[1])
    Require ($agent.Exit -eq 2 -and $agent.Text -match 'only a person') "an agent turning on $($pair[0]): exit $($agent.Exit) $($agent.Text)"
    $person = Invoke-OmlAsPerson $Oml @('config', 'set', $pair[0], $pair[1], '--dir', $c)
    Require ($person.Exit -eq 0) "a person sets $($pair[0]): exit $($person.Exit) $($person.Error)"
  }
  Require ((Run $c @('config', 'set', 'testing.dataHosts', '')).Exit -eq 0) 'an agent may clear testing.dataHosts'
  Require ((Run $c @('config', 'set', 'apply.allowPublic', 'off')).Exit -eq 0) 'an agent may turn apply.allowPublic off'
  Write-Host 'ok   config: apply.allowPublic and testing.dataHosts are guarded keys'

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
  if (-not $python) { Write-Host 'skip config: no Python 3.9 or newer, so the code.* keys were not followed into .oml/codemode/config.json' }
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
  foreach ($loosen in @(@('code.requireTerminal', 'off'), @('autoApprove.install', 'on'), @('autoApprove.deletes', 'on'), @('testing.ask', 'off'), @('hooks.bigDocs', 'off'), @('context.session', 'on'), @('context.onError', 'on'), @('context.budget', '4000'))) {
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
  foreach ($everyday in @(@('author', 'Agent Name'), @('ui.targets', 'desktop'), @('docs.folders', 'notes'), @('testing.browser', 'off'), @('testing.data', 'off'), @('memory.recall', 'off'), @('output.color', 'never'))) {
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
  # Not an agent's only by the flag: --ask and an agent variable around a console do not make a person.
  $r = Run $g @('config', 'set', 'autoApprove.publish', 'on', '--ask')
  Require ($r.Exit -eq 2) "--ask does not make a person: exit $($r.Exit) $($r.Text)"
  # --global is gone: it is an option the command does not take (exit 2, nothing written).
  $beforeGlobal = Get-Content $cfg -Raw
  $r = Run $g @('config', 'set', 'autoApprove.publish', 'on', '--global')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'Unknown option --global' -and (Get-Content $cfg -Raw) -ceq $beforeGlobal) "--global is not an option: $($r.Text)"
  Write-Host 'ok   config: an agent cannot loosen a guarded key (exit 2, command for the person, nothing written); a person can; everyday keys and turning a guard on stay open; --global is refused'

  # 9. The C# checks: author detection with injected inputs, the defaults snapshot against Settings (across the testing.*
  #    renames), the old test keys, the writer and its round trip, the old-defaults helper, the old per-user file.
  $t = (& $Oml config-test | Out-String).Trim()
  Require ($t -eq 'ok') "oml config-test: $t"
  Write-Host 'ok   config: config-test (author detection, defaults snapshot and notice, old test keys, writer, old per-user file)'

  # 10. The project file holds every setting with its real value and a comment; every write makes it whole again.
  $savedAppData = $env:APPDATA; $savedAuthor = $env:OML_AUTHOR
  try {
    $env:APPDATA = Join-Path $Tmp 'appdata'; $env:OML_AUTHOR = $null
    $made = & $Oml create whole --dir $Tmp --no-skill --no-hooks --no-library --no-doctor | ConvertFrom-Json
    $wholeFile = Join-Path $Tmp 'whole\.oml\oml-config.json'
    $text = (Get-Content $wholeFile -Raw) -replace "`r`n", "`n"
    $all = (Run (Join-Path $Tmp 'whole') @('config', 'show')).Json.settings
    Require ($text.StartsWith('// .oml/oml-config.json') -and $text -match '"version": 1,\n  "omlVersion": "\d+\.\d+\.\d+"') 'create: header, version and omlVersion'
    foreach ($s in $all) { Require ($text.Contains("// $($s.about)")) "create: no comment line for $($s.key)" }
    Require ($text -match '"rtl": false' -and $text -match '"accessibility": true' -and $text -match '"warmWorkers": 2,' -and $text -match '"targets": \["desktop", "tablet", "phone"\]' -and $text -match '"folders": \[\]' -and $text -match '"omlWrites": true') 'create: JSON booleans, numbers, arrays and the locked setting'
    $file = $text -replace '(?m)^\s*//.*$', '' | ConvertFrom-Json
    Require ($file.ui.rtl -is [bool] -and $file.performance.warmWorkers -is [long] -and $file.ui.targets.Count -eq 3) 'create: the file with its comments removed is plain JSON of the right types'
    Require (@(Select-String -Path $wholeFile -Pattern '"performance": \{').Count -eq 1) 'create: a section is written once'
    # A change rewrites the whole file in the same format; a reset writes the default value.
    $r = Run (Join-Path $Tmp 'whole') @('config', 'set', 'ui.rtl', 'on')
    $t2 = (Get-Content $wholeFile -Raw) -replace "`r`n", "`n"
    Require ($r.Exit -eq 0 -and $t2 -match '"rtl": true' -and ($t2 -replace '"rtl": true', '"rtl": false') -ceq $text) "set: the file is the same but for the value: $($r.Text)"
    $r = Run (Join-Path $Tmp 'whole') @('config', 'set', 'ui.rtl', 'off')
    Require (((Get-Content $wholeFile -Raw) -replace "`r`n", "`n") -ceq $text) 'reset: the default value is written back and the file stays whole'
    # Unknown keys stay, in a last section.
    Set-Content $wholeFile ($text -replace '"version": 1,', '"version": 1, "mystery": 7,') -Encoding utf8NoBOM -NoNewline
    Require ((Run (Join-Path $Tmp 'whole') @('config', 'set', 'ui.rtl', 'on')).Exit -eq 0) 'set with an unknown key in the file'
    $t3 = (Get-Content $wholeFile -Raw) -replace "`r`n", "`n"
    Require ($t3 -match '(?s)"performance".*"mystery": 7\n\}') 'an unknown key is kept in the last section'
    # A sparse file of 2.7.0 keeps working; the next write makes it whole.
    $sp = Fresh 'sparse'; Set-Content (Join-Path $sp '.oml\oml-config.json') '{ "version": 1, "ui": { "rtl": true } }' -Encoding utf8NoBOM
    $r = Run $sp @('config', 'show')
    Require ((@($r.Json.settings | Where-Object key -eq 'ui.rtl').value -eq 'true') -and (@($r.Json.settings | Where-Object key -eq 'ui.accessibility').source -eq 'default')) 'a sparse file: its value, defaults for the rest'
    Require ((Run $sp @('config', 'set', 'checks.review', 'off')).Exit -eq 0) 'set in a sparse file'
    $sf = (Get-Content (Join-Path $sp '.oml\oml-config.json') -Raw) | ConvertFrom-Json
    Require ($sf.ui.rtl -eq $true -and $sf.checks.review -eq $false -and $sf.ui.accessibility -eq $true -and $sf.omlVersion -match '^\d+\.\d+\.\d+$') 'the next write makes a sparse file whole'
    Write-Host 'ok   config: create and every write give the whole file (every setting, comments, omlVersion); unknown keys kept; a sparse file keeps working'

    # 11. The old per-user file is never read for a setting, never changed; create copies its non-default values once; oml config names it.
    $oldDir = Join-Path $Tmp 'appdata\oml-cli'; New-Item -ItemType Directory -Force $oldDir | Out-Null
    $oldFile = Join-Path $oldDir 'oml-config.json'
    $oldText = '{ "ui": { "themes": ["dark"] }, "author": "Old Name", "autoApprove": { "deletes": true }, "checks": { "review": true } }'
    Set-Content $oldFile $oldText -Encoding utf8NoBOM -NoNewline
    $og = Fresh 'oldglobal'
    $r = Run $og @('config', 'show')
    $theme = @($r.Json.settings | Where-Object key -eq 'ui.themes')[0]
    Require ($theme.value -eq 'light,dark' -and $theme.source -eq 'default') "the old file is not read: $($theme | ConvertTo-Json -Compress)"
    Require ($r.Json.oldGlobal -like "*$oldFile*" -and $r.Json.oldGlobal -like '*oml config set ui.themes dark*' -and $r.Json.oldGlobal -like '*oml config set autoApprove.deletes on*' -and $r.Json.oldGlobal -notlike '*checks.review*') "oml config show names the old file and the differing keys: $($r.Json.oldGlobal)"
    $r = Run $og @('config')
    Require ($r.Json.oldGlobal -like "*$oldFile*" -and $r.Json.oldGlobal -like '*oml config set author "Old Name"*') "bare oml config names it too: $($r.Text)"
    Require ((@($r.Json.profile) -join ' ') -notmatch 'Theme: dark') 'the old file does not change the profile'
    $copy = & $Oml create fromold --dir $Tmp --no-skill --no-hooks --no-library --no-doctor | ConvertFrom-Json
    $cf = Get-Content (Join-Path $Tmp 'fromold\.oml\oml-config.json') -Raw | ConvertFrom-Json
    Require ($cf.author -eq 'Old Name' -and ($cf.ui.themes -join ',') -eq 'dark' -and $cf.autoApprove.deletes -eq $true -and $cf.checks.review -eq $true) 'create copies the non-default values'
    Require ((@($copy.notes) -join ' ') -like "*$oldFile*" -and (@($copy.notes) -join ' ') -like '*ui.themes*') "create says what it copied: $($copy | ConvertTo-Json -Compress -Depth 4)"
    $r = Run (Join-Path $Tmp 'fromold') @('config', 'show')
    Require ($null -eq $r.Json.oldGlobal) "no line once the project holds the old values: $($r.Json.oldGlobal)"
    Require ((Get-Content $oldFile -Raw) -ceq $oldText) 'the old file was changed'
    Remove-Item $oldFile -Force
    Write-Host 'ok   config: the old per-user file is ignored, named by oml config with the commands, copied once by create, never changed'

    # 12. The author is found, and asked for only when nothing gives it: the setting, the Windows user name
    #     (not user, admin, administrator). The user name is the machine's own, so what is expected depends on it; the
    #     injected cases (Ana, USER, admin) are in oml config-test.
    $winUser = [Environment]::UserName.ToLowerInvariant()
    $shared = $winUser -in 'user', 'admin', 'administrator'
    $ad = Fresh 'authdet'
    $r = Run $ad @('config')
    $profileText = @($r.Json.profile) -join ' '
    if ($shared) { Require ($profileText -match 'ask the user which author name' -and $profileText -notmatch 'GitHub') "a shared Windows name is not an author, so the profile asks (and names no GitHub): $($r.Text)" }
    else { Require ($profileText -match [regex]::Escape("Author for what you create: $winUser.") -and $r.Text -notmatch 'ask the user which author') "an empty author is detected from the Windows user name: $($r.Text)" }
    Run $ad @('config', 'set', 'author', 'Ana Silva') | Out-Null
    Require ((@((Run $ad @('config')).Json.profile) -join ' ') -match 'Author for what you create: Ana Silva\.') 'the setting wins over detection'
    $env:OML_AUTHOR = 'Env Name'
    Require ((@((Run $ad @('config')).Json.profile) -join ' ') -match 'Author for what you create: Ana Silva\.') 'OML_AUTHOR is ignored: the setting stays'
    $show = (Run $ad @('config', 'show')).Json
    Require (@($show.ignoredVariables) -contains 'OML_AUTHOR is set but ignored: use author') "config show names the ignored variable: $($show.ignoredVariables)"
    $env:OML_AUTHOR = $null
    $made = & $Oml create authnew --dir $Tmp --no-skill --no-hooks --no-library --no-doctor
    $madeAuthor = (Get-Content (Join-Path $Tmp 'authnew\.oml\oml-config.json') -Raw | ConvertFrom-Json).author
    Require ($madeAuthor -eq $(if ($shared) { '' } else { $winUser })) "create writes the detected name as author: '$madeAuthor'"
    # (The profile's question when no name is found is checked in oml config-test with an injected detector.)
    $authorAbout = (@((Run (Fresh 'authabout') @('config', 'show')).Json.settings) | Where-Object key -eq 'author').about
    Require ($authorAbout -notmatch 'GitHub' -and $authorAbout -match 'Windows user name') "the author setting names no GitHub: $authorAbout"
    Write-Host 'ok   config: the author is detected from the Windows user name only (not user, admin, administrator), asked only as a last resort; no text names GitHub'

    # 13. The test settings moved into testing.*: old keys read from a file, mapped on the next write, named by config set.
    $o1 = Fresh 'oldtest'
    Set-Content (Join-Path $o1 '.oml\oml-config.json') '{ "omlVersion": "2.7.0", "checks": { "browser": true, "uiPreview": false, "testScenarios": false, "testData": false, "checkDiff": true, "validate": false }, "browser": "agent", "ask": { "testing": true, "testScenarios": false, "devUrl": true, "producerChoice": false }, "app": { "devUrl": "https://dev.example.com/Orders" } }' -Encoding utf8NoBOM
    $rows = @{}; foreach ($s in (Run $o1 @('config', 'show')).Json.settings) { $rows[$s.key] = $s.value }
    Require ($rows['testing.browser'] -eq 'agent' -and $rows['testing.uiPreview'] -eq 'false' -and $rows['testing.scenarios'] -eq 'false' -and $rows['testing.data'] -eq 'false' -and $rows['testing.beforeInstall'] -eq 'false' -and $rows['testing.ask'] -eq 'false' -and $rows['testing.devUrl'] -eq 'https://dev.example.com/Orders' -and $rows['ask.producerChoice'] -eq 'false') "old keys read into the new ones: $($rows | ConvertTo-Json -Compress)"
    Require (-not ($rows.Keys -match '^(checks\.(browser|uiPreview|testScenarios|testData|checkDiff|validate)|ask\.(testing|testScenarios|devUrl)|browser|app\.devUrl)$')) 'config show lists no old key'
    $o1Config = Run $o1 @('config')
    Require ($o1Config.Exit -eq 0 -and -not $o1Config.Json.problems) "old keys are no problem: $($o1Config.Text)"
    Require ((@($o1Config.Json.profile) -join ' ') -match 'oml test scenarios' -and (@($o1Config.Json.profile) -join ' ') -match 'oml test data' -and (@($o1Config.Json.profile) -join ' ') -match 'Not run:') 'the profile names what is off'
    Require ((Run $o1 @('config', 'set', 'ui.rtl', 'on')).Exit -eq 0) 'a write into a file with old keys'
    $oldText = Get-Content (Join-Path $o1 '.oml\oml-config.json') -Raw
    $w = ($oldText -replace '(?m)^\s*//.*$', '') | ConvertFrom-Json
    Require ($w.testing.browser -eq 'agent' -and $w.testing.uiPreview -eq $false -and $w.testing.scenarios -eq $false -and $w.testing.data -eq $false -and $w.testing.beforeInstall -eq $false -and $w.testing.ask -eq $false -and $w.testing.devUrl -eq 'https://dev.example.com/Orders' -and $w.omlVersion -eq '2.7.0') "the next write saves the mapped values under testing: $oldText"
    Require ($w.browser -isnot [string] -and $null -eq $w.app -and $null -eq $w.checks.browser -and $null -eq $w.checks.testScenarios -and $null -eq $w.ask.testing -and $null -eq $w.ask.devUrl -and $null -eq $w.checks.checkDiff) 'the next write saves only the new keys'
    # checks.browser=false is off, and wins over browser=agent; the older checks.qa too.
    $o2 = Fresh 'oldoff'; Set-Content (Join-Path $o2 '.oml\oml-config.json') '{ "checks": { "browser": false }, "browser": "agent" }' -Encoding utf8NoBOM
    Require ((@((Run $o2 @('config', 'show')).Json.settings) | Where-Object key -eq 'testing.browser').value -eq 'off') 'checks.browser=false is testing.browser off'
    $o3 = Fresh 'oldqa'; Set-Content (Join-Path $o3 '.oml\oml-config.json') '{ "checks": { "qa": false } }' -Encoding utf8NoBOM
    Require ((@((Run $o3 @('config', 'show')).Json.settings) | Where-Object key -eq 'testing.browser').value -eq 'off') 'checks.qa=false is testing.browser off'
    # config set of an old key names the new one and writes nothing.
    $o4 = Fresh 'oldset'; $before4 = Get-Content (Join-Path $o4 '.oml\oml-config.json') -Raw
    foreach ($pair in @(@('checks.browser', 'testing.browser'), @('browser', 'testing.browser'), @('checks.uiPreview', 'testing.uiPreview'), @('checks.testScenarios', 'testing.scenarios'), @('checks.testData', 'testing.data'), @('checks.checkDiff', 'testing.beforeInstall'), @('checks.validate', 'testing.beforeInstall'), @('ask.testing', 'testing.ask'), @('ask.testScenarios', 'testing.ask'), @('ask.devUrl', 'testing.ask'), @('app.devUrl', 'testing.devUrl'))) {
      $r = Run $o4 @('config', 'set', $pair[0], 'off')
      Require ($r.Exit -eq 2 -and $r.Json.error -match [regex]::Escape($pair[1]) -and $r.Json.error -match 'renamed') "config set $($pair[0]) names $($pair[1]): exit $($r.Exit) $($r.Text)"
    }
    Require ((Get-Content (Join-Path $o4 '.oml\oml-config.json') -Raw) -ceq $before4) 'a refused old key wrote the file'
    # testing.browser takes oml, agent and off only; testing.ask is guarded like ask.* (an agent may not turn it off).
    Require ((Run $o4 @('config', 'set', 'testing.browser', 'firefox')).Exit -eq 2) 'testing.browser firefox is refused'
    foreach ($v in 'agent', 'off', 'oml') { Require ((Run $o4 @('config', 'set', 'testing.browser', $v)).Exit -eq 0 -and ((Get-Content (Join-Path $o4 '.oml\oml-config.json') -Raw) -replace '(?m)^\s*//.*$', '' | ConvertFrom-Json).testing.browser -eq $v) "testing.browser $v" }
    $r = Run $o4 @('config', 'set', 'testing.ask', 'off')
    Require ($r.Exit -eq 2 -and $r.Json.error -match 'only a person at a terminal') "an agent cannot turn testing.ask off: $($r.Text)"
    # The profile never says oml refuses what it does not: the advisory settings only tell the agent what to skip.
    $o5 = Fresh 'advisory'
    foreach ($k in 'testing.uiPreview', 'testing.beforeInstall') { Run $o5 @('config', 'set', $k, 'off') | Out-Null }
    $advice = @((Run $o5 @('config')).Json.profile) -join ' '
    Require ($advice -match 'UI preview' -and $advice -match 'oml install still refuses new validation errors' -and $advice -notmatch 'refuses them') "advisory settings do not claim a refusal: $advice"
    Write-Host 'ok   config: the old test keys are read into testing.*, saved as the new keys, and named by config set'
  } finally {
    $env:APPDATA = $savedAppData; $env:OML_AUTHOR = $savedAuthor
  }
} finally { }
