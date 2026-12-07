# oml team-rules sync: a local folder source and a local bare git repository (both made here, no network): added, updated,
# unchanged, stale (kept), a local skill with the same name (conflict, --force), a file with a fake secret refused, a file
# without frontmatter skipped, the source remembered in the project config and repeated with no argument, --dry-run,
# a missing git (empty PATH) and a bad source. OML_SKILLS, OML_TEAM_RULES_CACHE and OML_GLOBAL_CONFIG point at scratch
# folders, so the user's skills, cache and config are never touched. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'tr-sync'
function Fail($m) { throw "team-rules sync: $m" }
function Require($condition, $message) { if (-not $condition) { Fail $message } }
function Call([string[]]$a) {
  $out = & $Oml @a 2>&1
  $text = ($out | ForEach-Object { "$_" }) -join "`n"
  $json = $null; try { $json = $text | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text; Json = $json }
}
function Skill([string]$dir, [string]$file, [string]$name, [string]$body = 'Rule one.') {
  New-Item -ItemType Directory -Force (Split-Path (Join-Path $dir $file)) | Out-Null
  Set-Content (Join-Path $dir $file) "---`nname: $name`ndescription: Use when you work on $name in Acme projects.`n---`n# $name`n`n## Rules`n`n$body`n"
}
$saved = @{}; foreach ($n in 'OML_SKILLS', 'OML_TEAM_RULES_CACHE', 'OML_GLOBAL_CONFIG') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
$savedPath = $env:PATH
Push-Location
try {
  $env:OML_SKILLS = Join-Path $Tmp 'installed'
  $env:OML_TEAM_RULES_CACHE = Join-Path $Tmp 'cache'
  $env:OML_GLOBAL_CONFIG = Join-Path $Tmp 'global.json'
  $project = Join-Path $Tmp 'project'; New-Item -ItemType Directory -Force (Join-Path $project '.oml') | Out-Null
  Set-Content (Join-Path $project '.oml\oml-config.json') '{ "version": 1 }'
  Set-Location $project

  # No source anywhere: the usage, exit 2.
  $r = Call 'team-rules', 'sync'
  Require ($r.Exit -eq 2 -and $r.Text -match 'sync <git-url\|folder>') "no source: $($r.Text)"
  $r = Call 'team-rules', 'sync', (Join-Path $Tmp 'nothing-here')
  Require ($r.Exit -eq 1 -and $r.Text -match 'not a folder or a git URL') "bad source: $($r.Text)"

  # A folder source.
  $src = Join-Path $Tmp 'shared'
  Skill $src 'acme-naming.md' 'acme-naming'
  Skill $src 'sub\acme-modules.md' 'acme-modules'
  Set-Content (Join-Path $src 'README.md') '# The shared rules'
  Skill $src 'bad-secret.md' 'acme-db' ('Connection: Server=db;Password=' + ('Ab1' * 6) + ';')
  New-Item -ItemType Directory -Force (Join-Path $src '.github') | Out-Null; Skill $src '.github\hidden.md' 'acme-hidden'

  $r = Call 'team-rules', 'sync', $src, '--dry-run'
  Require ($r.Exit -eq 1 -and $r.Json.dryRun -and (($r.Json.added | Sort-Object) -join ',') -eq 'acme-modules,acme-naming') "dry run: $($r.Text)"
  Require (-not (Test-Path $env:OML_SKILLS) -or @(Get-ChildItem $env:OML_SKILLS).Count -eq 0) 'dry run installed something'
  Require (-not ((Get-Content (Join-Path $project '.oml\oml-config.json') -Raw) -match 'teamRules')) 'dry run remembered the source'

  $r = Call 'team-rules', 'sync', $src
  Require ($r.Exit -eq 1 -and $r.Json.kind -eq 'folder') "sync: $($r.Text)"
  Require ((($r.Json.added | Sort-Object) -join ',') -eq 'acme-modules,acme-naming') "added: $($r.Text)"
  Require ($r.Json.refused.Count -eq 1 -and $r.Json.refused[0].file -eq 'bad-secret.md' -and $r.Json.refused[0].reason -match 'Remove it') "secret not refused: $($r.Text)"
  Require ($r.Json.skipped -contains 'README.md' -and -not ($r.Json.added -contains 'acme-hidden')) "skipped: $($r.Text)"
  Require (-not (Test-Path (Join-Path $env:OML_SKILLS 'acme-db.md'))) 'the secret file was installed'
  Require ((Test-Path (Join-Path $env:OML_SKILLS 'acme-naming.md')) -and (Test-Path (Join-Path $env:OML_SKILLS 'acme-modules.md'))) 'installed files missing'
  Require ($r.Json.remembered.saved -and $r.Json.remembered.scope -eq 'project') "remembered: $($r.Text)"
  Require ((Get-Content (Join-Path $project '.oml\oml-config.json') -Raw) -match 'teamRules') 'project config has no teamRules'

  # Remove the refused file; then a second run: all unchanged, exit 0, repeated with no argument.
  Remove-Item (Join-Path $src 'bad-secret.md')
  $r = Call 'team-rules', 'sync'
  Require ($r.Exit -eq 0 -and $r.Json.source -eq (Resolve-Path $src).Path -and $r.Json.unchanged -eq 2 -and $r.Json.added.Count -eq 0 -and $r.Json.updated.Count -eq 0) "repeat without argument: $($r.Text)"
  Require (-not $r.Json.remembered.saved) "remembered again: $($r.Text)"

  # An update, a new file, and a stale one (kept).
  Skill $src 'acme-naming.md' 'acme-naming' 'Rule two, changed.'
  Skill $src 'acme-new.md' 'acme-new'
  Remove-Item (Join-Path $src 'sub\acme-modules.md')
  $r = Call 'team-rules', 'sync'
  Require ($r.Exit -eq 0 -and ($r.Json.updated -join ',') -eq 'acme-naming' -and ($r.Json.added -join ',') -eq 'acme-new' -and ($r.Json.stale -join ',') -eq 'acme-modules') "update, add, stale: $($r.Text)"
  Require ((Get-Content (Join-Path $env:OML_SKILLS 'acme-naming.md') -Raw) -match 'changed') 'update not written'
  Require (Test-Path (Join-Path $env:OML_SKILLS 'acme-modules.md')) 'a stale skill was deleted'
  $r = Call 'team-rules', 'sync'
  Require ($r.Json.stale -contains 'acme-modules' -and $r.Json.unchanged -eq 2) "stale again: $($r.Text)"

  # A local skill that did not come from the source: conflict, kept; --force replaces it.
  Skill (Join-Path $Tmp 'local') 'mine.md' 'acme-own' 'My own rule.'
  $null = Call 'team-rules', 'add', (Join-Path $Tmp 'local\mine.md')
  Skill $src 'acme-own.md' 'acme-own' 'The source rule.'
  $r = Call 'team-rules', 'sync'
  Require ($r.Exit -eq 1 -and $r.Json.conflicts.Count -eq 1 -and $r.Json.conflicts[0].name -eq 'acme-own' -and $r.Json.conflicts[0].reason -match '--force') "conflict: $($r.Text)"
  Require ((Get-Content (Join-Path $env:OML_SKILLS 'acme-own.md') -Raw) -match 'My own rule') 'a local skill was replaced without --force'
  $r = Call 'team-rules', 'sync', '--force'
  Require ($r.Exit -eq 0 -and $r.Json.updated -contains 'acme-own') "--force: $($r.Text)"
  Require ((Get-Content (Join-Path $env:OML_SKILLS 'acme-own.md') -Raw) -match 'The source rule') '--force did not replace'
  Write-Host 'ok   team-rules sync (folder): added, updated, unchanged, stale kept, secret refused, README skipped, conflict, --force, remembered, repeat, --dry-run'

  # A bare git repository made here.
  $bare = Join-Path $Tmp 'rules.git'
  $work = Join-Path $Tmp 'rules-work'
  $git = @('-c', 'user.name=t', '-c', 'user.email=t@example.test', '-c', 'commit.gpgsign=false')
  & git init -q --bare $bare 2>&1 | Out-Null
  & git init -q $work 2>&1 | Out-Null
  Skill $work 'acme-git.md' 'acme-git'
  Set-Content (Join-Path $work 'secret.md') "---`nname: acme-key`ndescription: Use when you call the Acme service.`n---`nAWS key AKIAABCDEFGHIJKLMNOP is here."
  & git -C $work add -A 2>&1 | Out-Null
  & git -C $work @git commit -q -m one 2>&1 | Out-Null
  & git -C $work push -q $bare HEAD:refs/heads/main 2>&1 | Out-Null
  & git -C $bare symbolic-ref HEAD refs/heads/main 2>&1 | Out-Null
  $env:OML_SKILLS = Join-Path $Tmp 'installed2'
  $r = Call 'team-rules', 'sync', $bare
  Require ($r.Exit -eq 1 -and $r.Json.kind -eq 'git' -and ($r.Json.added -join ',') -eq 'acme-git' -and $r.Json.refused[0].file -eq 'secret.md') "git first sync: $($r.Text)"
  Require ($r.Json.remembered.saved) "git source not remembered: $($r.Text)"
  Skill $work 'acme-git.md' 'acme-git' 'Changed in git.'
  Remove-Item (Join-Path $work 'secret.md')
  & git -C $work add -A 2>&1 | Out-Null
  & git -C $work @git commit -q -m two 2>&1 | Out-Null
  & git -C $work push -q $bare HEAD:refs/heads/main 2>&1 | Out-Null
  $r = Call 'team-rules', 'sync'
  Require ($r.Exit -eq 0 -and ($r.Json.updated -join ',') -eq 'acme-git' -and $r.Json.source -eq $bare) "git second sync (fetch): $($r.Text)"
  Require ((Get-Content (Join-Path $env:OML_SKILLS 'acme-git.md') -Raw) -match 'Changed in git') 'git update not written'

  # A git URL with no git on PATH: the message says what to do. (A scratch PATH; the real one is restored below.)
  $env:PATH = (Join-Path $Tmp 'empty-path')
  New-Item -ItemType Directory -Force $env:PATH | Out-Null
  $r = Call 'team-rules', 'sync', 'https://git.example.test/team/rules.git'
  $env:PATH = $savedPath
  Require ($r.Exit -eq 2 -and $r.Text -match 'git is not installed' -and $r.Text -match 'sync <folder>') "no git: $($r.Text)"
  $r = Call 'team-rules', 'sync', 'https://user:hunter2@git.example.test/team/rules.git'
  Require ($r.Exit -eq 2 -and $r.Text -match 'credentials') "credentials in URL: $($r.Text)"
  Write-Host 'ok   team-rules sync (git): clone, fetch update, secret refused, remembered, no git gives the fix, credentials in a URL refused'
}
finally {
  $env:PATH = $savedPath
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Pop-Location
  Remove-TestWorkFolder $Tmp
}
