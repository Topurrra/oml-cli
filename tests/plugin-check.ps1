# oml plugin export, tools/pack-test.ps1 and tools/install.ps1.
# Light part (always): the export writes both layouts from the same content (Copilot: plugin.json, mcp.json, skills,
# com.github.copilot/agents; Claude Code: .claude-plugin/plugin.json, .mcp.json, skills, agents); every JSON file parses; the versions are
# oml's; the Agent Plugins schema's closed objects are respected; the four helper agents exist in both layouts with the right model and effort
# lines and name only commands and flags the usage text has; none reads a project file (no AGENTS.md, no skill/rules.md); team rules, --skills and
# --agents extras arrive; the marketplace wrapper lists the plugin; an existing export is refused without --force and left as it was.
# -Pack (about a minute, builds the app): tools/pack-test.ps1 into a scratch dist makes the zip and the nupkg; the zip holds what the other PC needs;
# install.ps1 -DryRun changes nothing, a scratch -Target with -NoPath installs, twice, and the installed oml runs and exports; the nupkg installs as a
# global tool into a scratch --tool-path and carries the skill, codemode, studio add-on and model. Never touches the real PATH, registry values,
# user profile or app configs: install.ps1 runs only with -DryRun, or with -NoPath and a scratch -Target.
param([string]$Oml, [string]$Tmp, [switch]$Pack)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'plugin'
$saved = @{}; foreach ($name in 'LOCALAPPDATA') { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
function Require($condition, $message) { if (-not $condition) { throw "plugin: $message" } }
function Call([string[]]$a) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $out = & $Oml @a 2>&1 } finally { $ErrorActionPreference = $prev }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = (($out | ForEach-Object { "$_" }) -join "`n") }
}
function Json([string]$path) { Require (Test-Path -LiteralPath $path -PathType Leaf) "missing $path"; try { Get-Content -Raw -LiteralPath $path | ConvertFrom-Json } catch { throw "plugin: $path is not JSON: $_" } }
function Frontmatter([string]$path) {
  $text = (Get-Content -Raw -LiteralPath $path) -replace "`r`n", "`n"
  $m = [regex]::Match($text, '\A---\n(.*?)\n---\n', 'Singleline')
  Require $m.Success "$path has no frontmatter"
  $h = @{}; foreach ($line in $m.Groups[1].Value -split "`n") { if ($line -match '^([A-Za-z-]+):\s*(.*)$') { $h[$Matches[1]] = $Matches[2] } }
  $h
}
$env:LOCALAPPDATA = Join-Path $Tmp 'localappdata' # company skills live below it (oml-cli\skills)
$version = (Call @('version')).Text | ConvertFrom-Json | ForEach-Object { $_.oml }

# Inputs: a team rule, extra skills (a folder and a loose file), extra agents (plain and .agent.md).
New-Item -ItemType Directory -Force (Join-Path $Tmp 'in') | Out-Null
$rule = Join-Path $Tmp 'in/acme-naming.md'
Set-Content $rule "---`nname: acme-naming`ndescription: Use when you name modules, entities or actions in Acme projects.`n---`nPrefix every module with Acme.`n" -Encoding utf8
Require ((Call @('skills', 'add', $rule)).Exit -eq 0) 'could not add the team rule'
$skillsIn = Join-Path $Tmp 'in/skills'; New-Item -ItemType Directory -Force (Join-Path $skillsIn 'extra-one') | Out-Null
Set-Content (Join-Path $skillsIn 'extra-one/SKILL.md') "---`nname: extra-one`ndescription: An extra skill for the plugin test.`n---`nBody one.`n" -Encoding utf8
Set-Content (Join-Path $skillsIn 'extra-two.md') "---`nname: extra-two`ndescription: A loose skill file for the plugin test.`n---`nBody two.`n" -Encoding utf8
$agentsIn = Join-Path $Tmp 'in/agents'; New-Item -ItemType Directory -Force $agentsIn | Out-Null
Set-Content (Join-Path $agentsIn 'acme-reviewer.md') "---`nname: acme-reviewer`ndescription: Reviews Acme modules.`ntools: Read, Grep`n---`nReview.`n" -Encoding utf8
Set-Content (Join-Path $agentsIn 'acme-tester.agent.md') "---`nname: acme-tester`ndescription: Tests Acme modules.`n---`nTest.`n" -Encoding utf8

# 1. The export.
$market = Join-Path $Tmp 'market'
$out = Join-Path $market 'oml'
$r = Call @('plugin', 'export', '--out', $out, '--marketplace', $market, '--skills', $skillsIn, '--agents', $agentsIn)
Require ($r.Exit -eq 0) "export failed (exit $($r.Exit)): $($r.Text)"
$result = $r.Text | ConvertFrom-Json
Require ($result.version -eq $version) "result version $($result.version) is not oml's $version"
Require ($result.files.Count -gt 20 -and $result.files -contains 'plugin.json' -and $result.files -contains '.claude-plugin/plugin.json') 'files list is short'
Require (($result.next -join "`n") -match 'claude plugin' -and ($result.next -join "`n") -match 'copilot plugin') 'next lacks the Claude Code or Copilot step'
Require ($result.written -eq $out) 'written is not the --out folder'
Write-Host 'ok   plugin: export writes the folder and prints written, files, next'

# 2. Both layouts, every JSON parses, versions are oml's.
$files = Get-ChildItem -LiteralPath $market -Recurse -File -Filter *.json
Require ($files.Count -ge 6) 'fewer JSON files than expected'
foreach ($f in $files) { Json $f.FullName | Out-Null }
$cp = Json (Join-Path $out 'plugin.json')
Require ($cp.'$schema' -eq 'https://agent-plugins.org/schemas/1.0.0/plugin.schema.json' -and $cp.name -eq 'oml' -and $cp.version -eq $version -and $cp.description) 'Copilot plugin.json fields'
$allowed = '$schema', 'name', 'version', 'description', 'author', 'homepage', 'repository', 'license', 'keywords', 'extensions'
foreach ($p in $cp.PSObject.Properties) { Require ($allowed -contains $p.Name) "Copilot plugin.json has '$($p.Name)', which the Agent Plugins schema does not allow" }
$cc = Json (Join-Path $out '.claude-plugin/plugin.json')
Require ($cc.name -eq 'oml' -and $cc.version -eq $version -and $cc.description) 'Claude Code plugin.json fields'
$cm = Json (Join-Path $out 'mcp.json')
Require ($cm.'$schema' -eq 'https://agent-plugins.org/schemas/1.0.0/mcp.schema.json') 'mcp.json $schema'
$s = $cm.mcpServers.oml
Require ($s.type -eq 'stdio' -and $s.command -eq 'oml' -and ($s.args -join ' ') -eq 'mcp') 'mcp.json server'
foreach ($p in $s.PSObject.Properties) { Require ('type', 'command', 'args', 'env', 'cwd' -contains $p.Name) "mcp.json server key '$($p.Name)' is closed by the schema" }
$dm = Json (Join-Path $out '.mcp.json')
Require ($dm.mcpServers.oml.command -eq 'oml' -and ($dm.mcpServers.oml.args -join ' ') -eq 'mcp' -and $dm.mcpServers.oml.type -eq 'stdio') '.mcp.json server'
Write-Host "ok   plugin: both layouts, every JSON parses, versions are oml's ($version)"

# 3. Skills.
$own = Join-Path $out 'skills/outsystems-oml'
Require ((Frontmatter (Join-Path $own 'SKILL.md')).name -eq 'outsystems-oml') 'oml skill name'
foreach ($rel in 'rules.md', 'reference/commands.md', 'recipes/README.md') { Require (Test-Path -LiteralPath (Join-Path $own $rel)) "the oml skill lacks $rel" }
foreach ($rel in 'agents', 'frontend', 'AGENTS.md') { Require (-not (Test-Path -LiteralPath (Join-Path $own $rel))) "the oml skill holds $rel" }
foreach ($n in 'acme-naming', 'extra-one', 'extra-two') { Require ((Frontmatter (Join-Path $out "skills/$n/SKILL.md")).name -eq $n) "skill $n" }
Write-Host 'ok   plugin: oml skill, team rule and --skills extras'

# 4. Agents.
$helpers = [ordered]@{ 'oml-parser' = 'low'; 'oml-search' = 'low'; 'oml-memory' = 'low'; 'oml-codemode' = 'medium' }
$catalog = (Call @('commands')).Text | ConvertFrom-Json
$usageOf = @{}; foreach ($c in $catalog.commands) { $usageOf[$c.name] = ($c.usage -join "`n") }
$global = '--json', '--human', '--pretty', '--timings', '--ask', '--help', '--no-profile'
foreach ($name in $helpers.Keys) {
  $claude = Join-Path $out "agents/$name.md"; $copilot = Join-Path $out "com.github.copilot/agents/$name.agent.md"
  $fc = Frontmatter $claude; $fp = Frontmatter $copilot
  Require ($fc.name -eq $name -and $fp.name -eq $name) "${name}: name"
  Require ($fc.description.Length -gt 40 -and $fp.description -eq $fc.description) "${name}: description"
  Require ($fc.model -eq 'haiku' -and $fc.effort -eq $helpers[$name] -and $fc.tools -match 'Read') "${name}: Claude Code model haiku, effort $($helpers[$name]), tools ($($fc.model), $($fc.effort), $($fc.tools))"
  Require ($fc.disallowedTools -match 'Write' -and $fc.disallowedTools -match 'Edit') "${name}: read-only tools"
  Require ($fp.tools -match 'read' -and -not $fp.ContainsKey('model') -and -not $fp.ContainsKey('effort')) "${name}: Copilot tools; no model without --helper-models, no effort key"
  $body = Get-Content -Raw -LiteralPath $claude
  Require ((Get-Content -Raw -LiteralPath $copilot).EndsWith($body.Substring($body.IndexOf("`n---`n", 4) + 5))) "${name}: both layouts have the same body"
  # No project file is read: no relative AGENTS.md or skill/rules.md; the rules come from commands.
  Require ($body -notmatch 'AGENTS\.md|skill[\\/]rules\.md|\.\./|skill[\\/]reference') "$name reads a project file"
  Require ($body -match 'oml doc rules' -and $body -match 'oml config') "$name does not call oml doc rules and oml config"
  # Drift: each command a backticked or fenced `oml <command> <word>` names exists, with its word; each flag is in that command's usage.
  $commandsNamed = New-Object System.Collections.Generic.List[string]
  foreach ($m in [regex]::Matches($body, '(?m)(?:`|^)oml ([a-z][a-z-]*)((?: [a-z][a-z-]*)?)')) {
    $cmd = $m.Groups[1].Value; $sub = $m.Groups[2].Value.Trim()
    Require ($usageOf.ContainsKey($cmd)) "$name names 'oml $cmd', which is not a command"
    # 'oml doc rules' names a doc topic, not a subcommand.
    if ($sub -and -not ($cmd -eq 'doc' -and $sub -eq 'rules')) {
      Require ($usageOf[$cmd] -match "(?<![\w-])$([regex]::Escape($sub))(?![\w-])") "$name names 'oml $cmd $sub', which the usage of $cmd does not have"
    }
    if ($cmd -notin $commandsNamed) { $commandsNamed.Add($cmd) }
  }
  $known = ($commandsNamed | ForEach-Object { $usageOf[$_] }) -join "`n"
  if ($commandsNamed -contains 'code') { $known += "`n" + (Call @('code', 'run', '--help')).Text }
  foreach ($flag in ([regex]::Matches($body, '(?<![\w-])--[a-z][a-z0-9-]*') | ForEach-Object { $_.Value } | Sort-Object -Unique)) {
    if ($global -contains $flag) { continue }
    Require ($known -match "(?<![\w-])$([regex]::Escape($flag))(?![\w-])") "$name uses $flag, which the usage text of ($($commandsNamed -join ', ')) does not have"
  }
}
# What each one must not be able to do.
$memory = Get-Content -Raw (Join-Path $out 'agents/oml-memory.md'); $fence = [regex]::Match($memory, '(?s)```\n(.*?)```').Groups[1].Value
Require ($fence -notmatch 'memory (add|retract|dream|init)') 'oml-memory lists a writing memory command'
Require ($memory -match 'Never run `oml memory add`') 'oml-memory does not forbid memory add'
$code = Get-Content -Raw (Join-Path $out 'agents/oml-codemode.md')
Require ($code -match 'Never run `approve`' -and $code -match 'Exit code 3' -and $code -match '--reuse') 'oml-codemode rules: approve, exit 3, --reuse'
Require ((Get-Content -Raw (Join-Path $out 'agents/oml-parser.md')) -match 'doc read' -and (Get-Content -Raw (Join-Path $out 'agents/oml-parser.md')) -match '--out') 'oml-parser: doc read and --out'
Require ((Get-Content -Raw (Join-Path $out 'agents/oml-search.md')) -match 'map uses' -and (Get-Content -Raw (Join-Path $out 'agents/oml-search.md')) -match 'doc warning') 'oml-search: map uses, doc warning'
foreach ($e in 'acme-reviewer', 'acme-tester') {
  $src = if ($e -eq 'acme-tester') { 'acme-tester.agent.md' } else { 'acme-reviewer.md' }
  $a = (Get-FileHash (Join-Path $agentsIn $src)).Hash
  Require ((Get-FileHash (Join-Path $out "agents/$e.md")).Hash -eq $a -and (Get-FileHash (Join-Path $out "com.github.copilot/agents/$e.agent.md")).Hash -eq $a) "extra agent $e in both layouts"
}
Write-Host 'ok   plugin: four helper agents, flags and commands from the usage text, no project file read, extras copied'

# 5. The marketplace wrapper.
foreach ($mf in '.claude-plugin/marketplace.json', '.github/plugin/marketplace.json') {
  $mj = Json (Join-Path $market $mf)
  Require ($mj.name -eq 'oml-local' -and $mj.owner.name -and $mj.plugins.Count -eq 1 -and $mj.plugins[0].name -eq 'oml' -and $mj.plugins[0].source -eq './oml') "$mf shape"
  Require (Test-Path -LiteralPath (Join-Path $market ($mj.plugins[0].source + '/.claude-plugin/plugin.json'))) "$mf source does not hold the plugin"
}
Write-Host 'ok   plugin: marketplace wrapper for Claude Code and Copilot'

# 6. Refusals: no overwrite without --force (nothing changes), a reserved name, no --out; --force and --helper-models replace.
$before = (Get-ChildItem -LiteralPath $out -Recurse -File | Sort-Object FullName | ForEach-Object { (Get-FileHash $_.FullName).Hash }) -join ','
$again = Call @('plugin', 'export', '--out', $out)
Require ($again.Exit -eq 2 -and $again.Text -match '--force') "second export without --force: exit $($again.Exit): $($again.Text)"
$after = (Get-ChildItem -LiteralPath $out -Recurse -File | Sort-Object FullName | ForEach-Object { (Get-FileHash $_.FullName).Hash }) -join ','
Require ($before -eq $after) 'a refused export changed files'
Require ((Call @('plugin', 'export', '--out', (Join-Path $Tmp 'x1'), '--name', 'claude-oml')).Exit -eq 2) 'a name Claude Code reserves is accepted'
Require ((Call @('plugin', 'export', '--out', (Join-Path $Tmp 'x1'), '--name', 'Bad Name')).Exit -eq 2) 'a bad name is accepted'
Require ((Call @('plugin', 'export')).Exit -eq 2) 'export without --out'
Require ((Call @('plugin', 'export', '--out', (Join-Path $Tmp 'x2'), '--agents', $skillsIn.Replace('skills', 'none'))).Exit -eq 2 -and -not (Test-Path (Join-Path $Tmp 'x2'))) 'a missing --agents folder wrote files'
$stray = Join-Path $out 'my-own-notes.txt'; Set-Content $stray 'mine'
$models = Call @('plugin', 'export', '--out', $out, '--force', '--helper-models', 'GPT-5 mini, Claude Haiku 4.5', '--claude-model', 'sonnet')
Require ($models.Exit -eq 0) "--force export failed: $($models.Text)"
Require ((Test-Path $stray) -and (Get-Content -Raw $stray).Trim() -eq 'mine') '--force removed a file the export does not own'
$fp = Get-Content -Raw (Join-Path $out 'com.github.copilot/agents/oml-parser.agent.md')
Require ($fp -match "(?m)^model: \['GPT-5 mini', 'Claude Haiku 4\.5'\]") "--helper-models is not in the Copilot agent: $fp"
Require ((Frontmatter (Join-Path $out 'agents/oml-parser.md')).model -eq 'sonnet') '--claude-model'
Require (-not (Test-Path (Join-Path $out 'skills/extra-one'))) '--force kept a skill the new export does not have'
Write-Host 'ok   plugin: refuses to overwrite without --force, --force keeps the person''s own files, --helper-models'

if ($Pack) {
$repo = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $Tmp 'dist'
$log = & pwsh -NoProfile -File (Join-Path $repo 'tools/pack-test.ps1') -OutDir $dist 2>&1 | ForEach-Object { "$_" }
Require ($LASTEXITCODE -eq 0) "pack-test.ps1 failed:`n$($log -join "`n")"
$zip = Join-Path $dist "oml-$version-test.zip"; $nupkg = Join-Path $dist "oml.$version.nupkg"
Require ((Test-Path $zip) -and (Test-Path $nupkg)) 'pack-test.ps1 wrote no zip or nupkg'
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Entries([string]$path) { $z = [IO.Compression.ZipFile]::OpenRead($path); try { @($z.Entries | ForEach-Object { $_.FullName }) } finally { $z.Dispose() } }
$entries = Entries $zip
foreach ($guide in 'README.md', 'SECURITY.md', 'docs/user/README.md', 'docs/user/install.md', 'docs/dashboard.png', 'docs/oml-full.md') {
  Require ($entries -contains "oml/$guide") "the offline guide lacks $guide"
}
foreach ($e in 'oml/oml.exe', 'oml/oml.dll', 'oml/skill/SKILL.md', 'oml/skill/AGENTS.md', 'oml/codemode/oml_code.py', 'oml/codemode/LICENSE', 'oml/studio/ServiceStudioBridge.dll', 'oml/potion-base-8M.omlv', 'oml/models/NOTICE.md',
  'oml/licenses/', 'oml/THIRD-PARTY-NOTICES.md', 'oml/prompts/FirstPrompt.md', 'plugin/oml/plugin.json', 'plugin/oml/.claude-plugin/plugin.json', 'plugin/oml/mcp.json', 'plugin/oml/.mcp.json',
  'plugin/.claude-plugin/marketplace.json', 'install.ps1', 'README-install.md') {
  Require ($entries | Where-Object { $_ -eq $e -or ($e.EndsWith('/') -and $_.StartsWith($e)) }) "the zip lacks $e"
}
Require (-not ($entries | Where-Object { $_ -match '(^|/)(__pycache__|tests)/|NOTES\.md' })) 'the zip holds codemode tests, caches or NOTES.md'
Write-Host "ok   pack: zip $([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB and nupkg $([math]::Round((Get-Item $nupkg).Length / 1MB, 1)) MB built in a scratch dist"

# The nupkg: a tool with everything oml needs at run time.
$tn = Entries $nupkg
foreach ($e in 'tools/net10.0/any/DotnetToolSettings.xml', 'tools/net10.0/any/oml.dll', 'tools/net10.0/any/skill/SKILL.md', 'tools/net10.0/any/skill/AGENTS.md', 'tools/net10.0/any/codemode/oml_code.py', 'tools/net10.0/any/codemode/codemode_runtime/cli.py',
  'tools/net10.0/any/studio/ServiceStudioBridge.dll', 'tools/net10.0/any/studio/ServiceStudioBridge.Hook.dll', 'tools/net10.0/any/potion-base-8M.omlv', 'tools/net10.0/any/models/NOTICE.md', 'tools/net10.0/any/prompts/FirstPrompt.md') {
  Require ($tn -contains $e) "the nupkg lacks $e"
}
$z = [IO.Compression.ZipFile]::OpenRead($nupkg); try { $settings = (New-Object IO.StreamReader($z.GetEntry('tools/net10.0/any/DotnetToolSettings.xml').Open())).ReadToEnd() } finally { $z.Dispose() }
Require ($settings -match 'Name="oml"' -and $settings -match 'EntryPoint="oml.dll"') "DotnetToolSettings.xml: $settings"
Require (-not ($tn | Where-Object { $_ -match '__pycache__|/tests/|NOTES\.md' })) 'the nupkg holds codemode tests, caches or NOTES.md'
$tool = Join-Path $Tmp 'tool'
$ti = & dotnet tool install oml --tool-path $tool --add-source $dist --ignore-failed-sources --version $version 2>&1 | ForEach-Object { "$_" }
Require ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $tool 'oml.exe'))) "dotnet tool install failed:`n$($ti -join "`n")"
$tv = & (Join-Path $tool 'oml.exe') version | ConvertFrom-Json
Require ($tv.oml -eq $version) "the installed tool reports $($tv.oml)"
$te = & (Join-Path $tool 'oml.exe') plugin export --out (Join-Path $Tmp 'tool-export') | ConvertFrom-Json
Require ($te.files -contains 'skills/outsystems-oml/SKILL.md') 'the tool cannot find its skill folder'
$cd = (& (Join-Path $tool 'oml.exe') code doctor 2>&1 | ForEach-Object { "$_" }) -join "`n"
Require ($cd -notmatch 'CodeModeMissing') "the tool cannot find the codemode folder: $cd"
Write-Host 'ok   pack: the nupkg installs as a global tool into a scratch folder; version, skill and codemode are found'

# install.ps1 from the extracted zip: -DryRun changes nothing; a scratch -Target with -NoPath installs, twice.
$ex = Join-Path $Tmp 'unzipped'; Expand-Archive -LiteralPath $zip -DestinationPath $ex
$target = Join-Path $Tmp 'installed'
$userPath = { [string][Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment').GetValue('Path', '', 'DoNotExpandEnvironmentNames') }
$pathBefore = & $userPath
$dry = (& pwsh -NoProfile -File (Join-Path $ex 'install.ps1') -DryRun -Target $target -RegisterPlugin 2>&1 | ForEach-Object { "$_" }) -join "`n"
Require ($LASTEXITCODE -eq 0 -and $dry -match '\[dry-run\] would: copy' -and $dry -match 'would: add .* to your user Path' -and $dry -match 'claude plugin marketplace add' -and $dry -match 'copilot plugin install') "install -DryRun output:`n$dry"
Require (-not (Test-Path -LiteralPath $target)) 'install -DryRun created the target'
Require ((& $userPath) -eq $pathBefore) 'install -DryRun changed the user Path'
$wp = Get-Command powershell -ErrorAction SilentlyContinue
if ($wp) {
  $d5 = (& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $ex 'install.ps1') -WhatIf -Target $target 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($LASTEXITCODE -eq 0 -and $d5 -match '\[dry-run\]' -and -not (Test-Path -LiteralPath $target)) "install -WhatIf under Windows PowerShell 5.1:`n$d5"
}
foreach ($round in 1, 2) {
  $run = (& pwsh -NoProfile -File (Join-Path $ex 'install.ps1') -Target $target -NoPath 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($LASTEXITCODE -eq 0 -and $run -match 'Path: skipped' -and $run -match 'Nothing was registered') "install round $($round):`n$run"
  Require ((Test-Path (Join-Path $target 'oml.exe')) -and (Test-Path (Join-Path $target 'plugin/oml/plugin.json')) -and (Test-Path (Join-Path $target '.oml-test-install'))) "install round $($round): files missing"
}
Require ((& $userPath) -eq $pathBefore) 'install -NoPath changed the user Path'
Require ((& (Join-Path $target 'oml.exe') version | ConvertFrom-Json).oml -eq $version) 'the installed oml does not report its version'
$ie = & (Join-Path $target 'oml.exe') plugin export --out (Join-Path $Tmp 'installed-export') | ConvertFrom-Json
Require ($ie.files -contains 'skills/outsystems-oml/SKILL.md') 'the installed oml cannot find its skill folder'
$mine = Join-Path $Tmp 'somebody-else'; New-Item -ItemType Directory $mine | Out-Null; Set-Content (Join-Path $mine 'keep.txt') 'x'
$refused = (& pwsh -NoProfile -File (Join-Path $ex 'install.ps1') -Target $mine -NoPath 2>&1 | ForEach-Object { "$_" }) -join "`n"
Require ($LASTEXITCODE -ne 0 -and $refused -match 'not empty' -and (Test-Path (Join-Path $mine 'keep.txt')) -and -not (Test-Path (Join-Path $mine 'oml.exe'))) "install into a folder that is not oml's:`n$refused"
Write-Host 'ok   pack: install.ps1 -DryRun changes nothing; a scratch -Target with -NoPath installs twice; a folder that is not oml''s is refused'
}
} finally {
  foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
  Remove-TestWorkFolder $Tmp
}
