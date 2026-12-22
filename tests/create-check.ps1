# oml create: a project folder with its layout, memory, the agent's skill, .gitignore and PROJECT.md; with --in,
# the modules copied in and the application map built under the project's name. Refusals: a folder with files, a bad
# name, a bad input. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'create'
$saved = @{}; foreach ($n in 'LOCALAPPDATA', 'OML_AUTHOR', 'APPDATA') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
try {
  function Require($condition, $message) { if (-not $condition) { throw "create: $message" } }
  function Json { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a; ($out -join "`n") | ConvertFrom-Json }
  # Each project this check makes gets warm off and usage.log off (a project's own config replaces the run config above it).
  function Quiet([string]$Folder) {
    Push-Location $Folder
    try { & $Oml config set performance.warm off | Out-Null; & $Oml config set usage.log off | Out-Null } finally { Pop-Location }
  }
  $env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'
  # No old per-user config is copied.
  $env:OML_AUTHOR = $null; $env:APPDATA = Join-Path $Tmp 'appdata'

  # 1. Without modules: the layout, memory, skill; no hooks.
  $r = Json create alpha --dir $Tmp --no-library --no-doctor
  $root = Join-Path $Tmp 'alpha'
  Require ($LASTEXITCODE -eq 0 -and $r.folder -eq $root) "create: $($r | ConvertTo-Json -Compress)"
  foreach ($p in 'modules', 'staged', 'changes', 'browser', 'mocks', 'scenarios', '.oml\memory\memory.wal', '.oml\map.json', '.oml\oml-config.json', 'skill\SKILL.md', 'skill\frontend\README.md', 'skill\frontend\LICENSE.txt', 'skill\frontend\better-motion\recipes.md', 'AGENTS.md', 'CLAUDE.md', '.gitignore', 'PROJECT.md') {
    Require (Test-Path (Join-Path $root $p)) "missing $p"
  }
  Require (-not (Test-Path (Join-Path $root 'specs'))) 'oml create made specs/: that folder is left to GitHub Spec Kit (oml uses changes/)'
  Quiet $root
  Require ((Get-Content (Join-Path $root 'CLAUDE.md') -Raw).Trim() -eq '@AGENTS.md') 'CLAUDE.md imports AGENTS.md'
  # Hooks are opt-in: create writes none, and names oml hooks install as optional.
  Require (-not (Test-Path (Join-Path $root '.claude')) -and -not (Test-Path (Join-Path $root '.codex')) -and -not (Test-Path (Join-Path $root '.gemini'))) 'no hooks by default'
  Require (@($r.optional | Where-Object { $_ -like 'oml hooks install*' }).Count -eq 1) "optional names oml hooks install: $($r.optional -join '; ')"
  Require ((Get-Content (Join-Path $root '.gitignore') -Raw) -match '(?m)^staged/') '.gitignore'
  # Specialist agents: their sources travel with skill/, no agent file is installed, .oml/work/ (scratch copies) stays out of git.
  Require ((Get-Content (Join-Path $root '.gitignore') -Raw) -match '(?m)^\.oml/work/') '.gitignore has .oml/work/'
  foreach ($p in 'skill/agents/oml-review.md', 'skill/domain/oml-data/SKILL.md', 'skill/domain/oml-logic/SKILL.md', 'skill/domain/oml-ui/SKILL.md') { Require (Test-Path (Join-Path $root $p)) "missing $p" }
  Require (-not (Test-Path (Join-Path $root '.claude/agents')) -and -not (Test-Path (Join-Path $root '.github/agents')) -and -not (Test-Path (Join-Path $root '.codex/agents')) -and -not (Test-Path (Join-Path $root '.gemini/agents')) -and -not (Test-Path (Join-Path $root '.qwen')) -and -not (Test-Path (Join-Path $root '.cursor'))) 'create installed agent files'
  Require (@($r.optional | Where-Object { $_ -like 'oml agents install*' }).Count -eq 1) "optional names oml agents install: $($r.optional -join '; ')"
  Require (@($r.ready | Where-Object { $_.step -in 'folders', 'memory', 'config', 'skill' -and $_.status -eq 'done' }).Count -eq 4 -and @($r.ready | Where-Object { $_.step -in 'library', 'doctor' -and $_.status -eq 'skipped' }).Count -eq 2) "ready list: $($r.ready | ConvertTo-Json -Compress)"
  Require ((Get-Content (Join-Path $root '.oml\oml-config.json') -Raw | ConvertFrom-Json).ui.targets.Count -eq 3) 'oml-config.json has the defaults'
  Push-Location $root
  try {
    $m = Json memory add "alpha uses the Core layer for entities" --kind decision
    Require ($LASTEXITCODE -eq 0 -and $m.id -eq 0) "memory works in the new project: $($m | ConvertTo-Json -Compress)"
  } finally { Pop-Location }
  Write-Host 'ok   create: layout, memory, skill (with skill/frontend), AGENTS.md, CLAUDE.md, no hooks, .gitignore, PROJECT.md'

  # 1a. --author goes into the project's config; without it, setting one is the first optional step.
  # The author is the Windows user name unless it is shared (user, admin, administrator): then setting one is the first optional step.
  $sharedName = [Environment]::UserName.ToLowerInvariant() -in 'user', 'admin', 'administrator'
  if ($sharedName) { Require (@($r.optional)[0] -like 'oml config set author*') "create without --author: $($r.optional -join ' | ')" }
  else { Require (-not (@($r.optional) -like 'oml config set author*')) "create without --author on a machine with a user name: $($r.optional -join ' | ')" }
  $a = Json create author-x --dir $Tmp --author "Ana Silva" --no-skill --no-hooks --no-library --no-doctor
  Require ($LASTEXITCODE -eq 0 -and (Get-Content (Join-Path $Tmp 'author-x\.oml\oml-config.json') -Raw | ConvertFrom-Json).author -eq 'Ana Silva' -and -not (@($a.optional) -like 'oml config set author*')) "create --author: $($a | ConvertTo-Json -Compress)"
  $x = Json create author-y --dir $Tmp --author ('a' * 101) --no-skill --no-hooks --no-library --no-doctor
  Require ($LASTEXITCODE -eq 2 -and -not (Test-Path (Join-Path $Tmp 'author-y'))) 'create --author with a name over 100 characters was not refused, or made a folder'
  Write-Host 'ok   create --author: written to .oml/oml-config.json; refused when too long'

  # 1a2. A removed variable is ignored: OML_AUTHOR set changes nothing, and oml config show names it.
  Push-Location (Join-Path $Tmp 'author-x')
  try {
    $env:OML_AUTHOR = 'Ben Costa'
    $cfg = Json config show
    Require (@($cfg.ignoredVariables) -contains 'OML_AUTHOR is set but ignored: use author') "config show does not name OML_AUTHOR as ignored: $($cfg | ConvertTo-Json -Compress -Depth 4)"
    Require ((Get-Content (Join-Path $Tmp 'author-x\.oml\oml-config.json') -Raw | ConvertFrom-Json).author -eq 'Ana Silva') 'the config author changed'
  } finally { $env:OML_AUTHOR = $null; Pop-Location }
  Write-Host 'ok   create: a set OML_AUTHOR is ignored and named by oml config show'

  # 1b. project refresh: an older or edited copy is brought up to this oml; the project's own files stay; the config is written whole, every value kept.
  $version = (Get-Content (Join-Path $root 'skill\.oml-version') -Raw).Trim()
  Require ($version -match '^\d+\.\d+\.\d+$') "create did not stamp skill/.oml-version: $version"
  # create wrote the full file: every setting of `oml config example` with its description line above it.
  $cfgFile = Join-Path $root '.oml\oml-config.json'
  $have = @((Get-Content $cfgFile -Encoding utf8) | ForEach-Object { $_.Trim() })
  $want = @((& $Oml config example) | Select-Object -Skip 2 | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^//' -or $_ -match '^"[A-Za-z.]+": ' })
  $missing = @($want | Where-Object { $_ -notmatch '^"(author|version)"' -and $have -notcontains $_ -and -not ($_ -match '^"([A-Za-z.]+)": ' -and @($have | Where-Object { $_ -like ('"' + $Matches[1] + '":*') }).Count -gt 0) })
  Require ($missing.Count -eq 0) "create's .oml/oml-config.json lacks a setting or description of oml config example: $($missing[0..2] -join ' | ')"
  Require (@($have | Where-Object { $_ -like '// *' }).Count -ge 60) 'create wrote the config without the descriptions'
  Write-Host 'ok   create: .oml/oml-config.json has every setting with its description'
  & $Oml config set ui.targets desktop --dir $root | Out-Null
  # An older file: stamped by an older oml, a description line removed, a key oml does not know.
  $txt = (Get-Content $cfgFile -Raw -Encoding utf8) -replace '"omlVersion": "[^"]+"', '"omlVersion": "2.0.0"'
  $txt = [regex]::Replace($txt, '(?m)^\s*// [^\r\n]*\r?\n', { param($m) if ($script:dropped -lt 5) { $script:dropped++; '' } else { $m.Value } })
  $txt = $txt -replace '\}\s*$', ', "myNote": "keep" }'
  [IO.File]::WriteAllText($cfgFile, $txt, [Text.UTF8Encoding]::new($false))
  Set-Content (Join-Path $root 'skill\.oml-version') '0.1.0'
  Set-Content (Join-Path $root 'skill\SKILL.md') 'old'
  Set-Content (Join-Path $root 'skill\mine.md') 'project note'
  $beforeCfg = Get-Content $cfgFile -Raw -Encoding utf8
  $dry = Json project refresh --dir $root --dry-run
  Require ($LASTEXITCODE -eq 0 -and $dry.dryRun -eq $true -and $dry.skill.from -eq '0.1.0' -and $dry.conflicts -contains 'skill/SKILL.md' -and $dry.config.result -eq 'would rewrite') "project refresh --dry-run: $($dry | ConvertTo-Json -Compress -Depth 5)"
  Require ((Get-Content (Join-Path $root 'skill\SKILL.md') -Raw).Trim() -eq 'old' -and (Get-Content $cfgFile -Raw -Encoding utf8) -eq $beforeCfg -and (Get-Content (Join-Path $root 'skill\.oml-version') -Raw).Trim() -eq '0.1.0') '--dry-run changed a file'
  Write-Host 'ok   project refresh --dry-run: lists the skill and config changes, writes nothing'
  $s = Json project refresh --dir $root
  Require ($LASTEXITCODE -eq 0 -and $s.skill.from -eq '0.1.0' -and $s.skill.to -eq $version -and $s.conflicts -contains 'skill/SKILL.md' -and $s.config.result -eq 'rewritten' -and $s.config.valuesKept -eq $true) "project refresh: $($s | ConvertTo-Json -Compress -Depth 5)"
  Require ((Get-Content (Join-Path $root 'skill\SKILL.md') -Raw).Trim() -eq 'old' -and (Test-Path (Join-Path $root 'skill\mine.md'))) 'project refresh overwrote the customized skill or removed the project file'
  $after = Get-Content $cfgFile -Raw -Encoding utf8
  $afterJson = $after | ConvertFrom-Json
  Require (@($afterJson.ui.targets).Count -eq 1 -and $afterJson.ui.targets[0] -eq 'desktop' -and $afterJson.myNote -eq 'keep' -and $afterJson.omlVersion -eq $version) "project refresh changed a config value or did not stamp it: $after"
  Require (@(($after -split "`n") | Where-Object { $_.Trim() -like '// *' }).Count -ge 60) 'project refresh did not restore the descriptions'
  $again = Json project refresh --dir $root
  Require ($again.config.result -eq 'unchanged' -and $again.skill.updated -eq 0 -and $again.agentsMd -eq 'unchanged') "a second project refresh changes something: $($again | ConvertTo-Json -Compress -Depth 5)"
  Write-Host 'ok   project refresh: edited skill and project files kept, config written whole with values and unknown keys kept, the second run changes nothing'
  # The old name: one line naming the new command, exit 2, and no help line.
  $old = & $Oml skill refresh --dir $root
  Require ($LASTEXITCODE -eq 2 -and ($old -join ' ') -match 'oml project refresh' -and @($old).Count -eq 1) "oml skill refresh: $($old -join ' ')"
  $help = (& $Oml help --all) -join "`n"
  Require ($help -match 'oml project refresh' -and $help -notmatch 'skill refresh') 'help still names skill refresh, or lacks project refresh'
  $bad = Json project refresh --dir $Tmp
  Require ($LASTEXITCODE -eq 2) "project refresh in a folder that is no project was not refused: $($bad | ConvertTo-Json -Compress)"
  Write-Host 'ok   oml skill refresh: one pointer line, exit 2, not in help; project refresh in a non-project folder refused'

  # 2. With modules: copied in, and the map built under the project's name.
  & $Oml new (Join-Path $Tmp 'is-blank.oml') --name CrmIS --kind CrossDevice | Out-Null
  $src = Join-Path $Tmp 'src'; New-Item -ItemType Directory $src | Out-Null
  $a = Json apply (Join-Path $Tmp 'is-blank.oml') (Join-Path $PSScriptRoot 'map-is.json') (Join-Path $src 'CrmIS.oml')
  Require $a.saved 'fixture'
  $r = Json create beta --dir $Tmp --in $src --no-skill --no-hooks --no-library --no-doctor
  $beta = Join-Path $Tmp 'beta'
  Quiet $beta
  Require ($LASTEXITCODE -eq 0 -and $r.map.project -eq 'beta' -and $r.map.read -eq 1 -and (Test-Path (Join-Path $beta 'modules\CrmIS.oml'))) "create --in: $($r | ConvertTo-Json -Compress -Depth 4)"
  Require (-not (Test-Path (Join-Path $beta 'skill')) -and -not (Test-Path (Join-Path $beta '.claude')) -and -not (Test-Path (Join-Path $beta '.codex'))) '--no-skill and --no-hooks'
  Push-Location $beta
  try { Require ((Json map overview).totals.modules -eq 1) 'map overview in the new project without --project' } finally { Pop-Location }
  Write-Host 'ok   create --in: modules copied, the map built and remembered by the folder'

  # 3. Refusals.
  $x = Json create alpha --dir $Tmp
  Require ($LASTEXITCODE -eq 2 -and $x.error -like '*not empty*') 'existing folder'
  $x = Json create Bad_Name --dir $Tmp
  Require ($LASTEXITCODE -eq 2 -and $x.error -like '*lower-case*') 'bad name'
  $x = Json create gamma --dir $Tmp --in (Join-Path $Tmp 'missing')
  Require ($LASTEXITCODE -eq 2 -and -not (Test-Path (Join-Path $Tmp 'gamma'))) 'bad input creates nothing'
  Write-Host 'ok   create: refuses a folder with files, a bad name and a bad input (and creates nothing)'

  # A path is the parent folder and the name; missing folders are made. --hooks installs one agent's hooks.
  $deep = Join-Path $Tmp 'deep\er'
  $r = Json create (Join-Path $deep 'gamma') --hooks copilot --no-library --no-doctor
  $gamma = Join-Path $deep 'gamma'
  Require ($LASTEXITCODE -eq 0 -and $r.folder -eq $gamma -and (Test-Path (Join-Path $gamma '.github\hooks\oml.json'))) "create <path> --hooks copilot: $($r | ConvertTo-Json -Compress)"
  Require (@($r.ready | Where-Object { $_.step -eq 'hooks' -and $_.status -eq 'done' }).Count -eq 1 -and @($r.optional | Where-Object { $_ -like 'oml hooks install*' }).Count -eq 0) "create hooks step and optional: $($r | ConvertTo-Json -Compress)"
  $r = Json create (Join-Path $Tmp 'Upper')
  Require ($LASTEXITCODE -eq 2 -and $r.hint -eq 'Use upper.') "a path with an upper-case name: $($r | ConvertTo-Json -Compress)"
  # A bare oml create: the usage and the line that names --ask (a person learns it without reading the reference).
  $out = & $Oml create 2>&1 | Out-String
  Require ($LASTEXITCODE -eq 2 -and $out -match 'oml create --ask') "a bare oml create does not name --ask: $out"
  # No name and no --ask: the usage, never a question (an agent's console would wait for an answer).
  $out = "Zeta`n" | & $Oml create --no-library --no-doctor 2>&1 | Out-String
  Require ($LASTEXITCODE -eq 2 -and $out -match 'oml create \[<project' -and $out -notmatch '\?' -and -not (Test-Path (Join-Path $Tmp 'zeta'))) "create without a name or --ask: $out"
  # Asked, for a person who adds --ask (it asks also with redirected input, so the test answers through a pipe): name, folder, modules, author, server, agent, yes.
  $answers = "Delta`n$Tmp`n`nAna Dev`ndev.example.com`n1`ny`n"
  $out = $answers | & $Oml create --ask --no-library --no-doctor 2>&1 | Out-String
  $delta = Join-Path $Tmp 'delta'
  Require ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $delta '.claude\settings.local.json')) -and $out -match 'The same as: oml create delta') "create asked: $out"
  Require ((Get-Content (Join-Path $delta '.oml\oml-config.json') -Raw | ConvertFrom-Json).author -eq 'Ana Dev') 'create asked: author'
  $out = "eps`n$Tmp`n`n`n`n0`nn`n" | & $Oml create --ask 2>&1 | Out-String
  Require ($LASTEXITCODE -eq 2 -and -not (Test-Path (Join-Path $Tmp 'eps'))) "create asked, answered no: $out"
  Write-Host 'ok   create: a path makes missing folders, --hooks, and the questions for a person (no creates nothing)'
} finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestWorkFolder $Tmp
}
