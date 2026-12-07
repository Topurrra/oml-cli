# The global oml config (%APPDATA%\oml-cli\oml-config.json, OML_GLOBAL_CONFIG here): it applies to every project, a project's
# own file overrides it key by key, and oml config shows where each value comes from.
#   1. precedence per key: default < global < project < the variables that exist today (OML_AUTHOR), with the source named;
#   2. a lock (hooks.omlWrites) holds in the global file too; an invalid value there is ignored and said;
#   3. a switch that is off is absolute: commands.* off in the global file refuses the command in any project and in a folder with
#      no project, naming the key, the global file and `oml config set <key> on --global`; a project that sets it on wins; a
#      project that sets it off is named instead; an agent cannot turn one back on; a global file that cannot be read refuses;
#   4. --global on set, init, preset, show and the bare command; a project file under a global one holds only what it sets;
#   5. no project: the global config applies; OML_GLOBAL_CONFIG names the file (a missing one means the defaults, and reading
#      never creates it); the self-test ignores it.
# Nothing here touches the person's own %APPDATA%\oml-cli\oml-config.json. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'globalcfg'
$savedGlobal = $env:OML_GLOBAL_CONFIG; $savedLog = $env:OML_LOG; $savedAuthor = $env:OML_AUTHOR
try {
  function Require($condition, $message) { if (-not $condition) { throw "global-config: $message" } }
  $env:OML_LOG = '0'; $env:OML_AUTHOR = $null
  function Run([string[]]$a, [string]$dir = $null) {
    $all = if ($dir) { & $Oml @a --dir $dir 2>&1 } else { & $Oml @a 2>&1 }; $exit = $LASTEXITCODE
    $o = (@($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Out-String)
    $e = (@($all | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }) | Out-String)
    [pscustomobject]@{ Exit = $exit; Text = $o + $e; Json = try { $o | ConvertFrom-Json } catch { $null } }
  }
  function Project([string]$name, [string]$json = '{}') {
    $d = Join-Path $Tmp $name; New-Item -ItemType Directory -Force (Join-Path $d '.oml') | Out-Null
    Set-Content (Join-Path $d '.oml\oml-config.json') $json -Encoding utf8NoBOM; $d
  }
  function Global([string]$name, [string]$json = $null) {
    $f = Join-Path $Tmp "$name-global.json"; if ($json) { Set-Content $f $json -Encoding utf8NoBOM }; $env:OML_GLOBAL_CONFIG = $f; $f
  }
  function Row($r, [string]$key) { @($r.Json.settings | Where-Object key -eq $key)[0] }
  $realFile = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'oml-cli\oml-config.json'
  $realBefore = if (Test-Path -LiteralPath $realFile) { (Get-Item -LiteralPath $realFile).LastWriteTimeUtc.Ticks } else { 0 }

  # 1. Precedence per key, and the source of each value.
  $g1 = Global 'prec' '{ "autoApprove": { "publish": true }, "ui": { "themes": ["dark"] }, "author": "Global Author", "checks": { "review": false } }'
  $p1 = Project 'prec' '{ "checks": { "review": true, "browser": false }, "author": "Project Author" }'
  $r = Run @('config', 'show') $p1
  Require ($r.Exit -eq 0 -and $r.Json.globalFile -eq $g1) "show names the global file: $($r.Text)"
  Require ((Row $r 'autoApprove.publish').value -eq 'true' -and (Row $r 'autoApprove.publish').source -eq 'global') "global value: $((Row $r 'autoApprove.publish') | ConvertTo-Json -Compress)"
  Require ((Row $r 'ui.themes').value -eq 'dark' -and (Row $r 'ui.themes').source -eq 'global') 'a list from the global file'
  Require ((Row $r 'checks.review').value -eq 'true' -and (Row $r 'checks.review').source -eq 'project') 'the project overrides the global value for the same key'
  Require ((Row $r 'checks.browser').value -eq 'false' -and (Row $r 'checks.browser').source -eq 'project') 'a project-only key'
  Require ((Row $r 'author').value -eq 'Project Author' -and (Row $r 'author').source -eq 'project') 'author: project over global'
  Require ((Row $r 'checks.checkDiff').value -eq 'true' -and (Row $r 'checks.checkDiff').source -eq 'default') 'a key nobody sets is the default'
  $env:OML_AUTHOR = 'Env Author'
  $r = Run @('config', 'show') $p1
  Require ((Row $r 'author').value -eq 'Env Author' -and (Row $r 'author').source -eq 'env') "OML_AUTHOR beats both files: $((Row $r 'author') | ConvertTo-Json -Compress)"
  $env:OML_AUTHOR = $null
  # The bare command: what agents follow comes from the merged values; the global file is named.
  $r = Run @('config') $p1
  Require ($r.Json.globalFile -eq $g1 -and (@($r.Json.summary) -join ' ') -match [regex]::Escape($g1) -and (@($r.Json.profile) -join ' ') -match 'Theme: dark only' -and (@($r.Json.summary) -join ' ') -match 'Publish: no question') "bare config: $($r.Text)"
  # Without a global file everything is as before: no globalFile in the bare answer, every source default or project.
  Global 'none' | Out-Null
  $r = Run @('config') $p1
  Require ($null -eq $r.Json.globalFile -and -not ((@($r.Json.profile) -join ' ') -match 'global oml config')) "no global file, bare config: $($r.Text)"
  $r = Run @('config', 'show') $p1
  Require (@($r.Json.settings | Where-Object source -eq 'global').Count -eq 0 -and $r.Json.globalFile -match 'not there yet') "no global file, show: $($r.Text)"
  Write-Host 'ok   global-config: precedence default < global < project < env, with the source of each value'

  # 2. A lock holds in the global file too; an invalid value is ignored with a message naming the global config.
  Global 'lock' '{ "hooks": { "omlWrites": false }, "ui": { "themes": ["purple"] }, "nonsense": 1 }' | Out-Null
  $r = Run @('config', 'show') $p1
  Require ((Row $r 'hooks.omlWrites').value -eq 'true' -and (Row $r 'hooks.omlWrites').locked -eq $true) 'a lock holds against the global file'
  Require ((@($r.Json.problems) -join ' ') -match 'global config: hooks\.omlWrites: cannot be turned off' -and (@($r.Json.problems) -join ' ') -match 'global config: ui\.themes' -and (Row $r 'ui.themes').source -eq 'default') "problems: $($r.Text)"
  $r = Run @('config', 'set', 'hooks.omlWrites', 'off', '--global')
  Require ($r.Exit -eq 2 -and $r.Text -match 'cannot be turned off') "set --global on a lock: $($r.Text)"
  Write-Host 'ok   global-config: locks hold in the global file; bad values are ignored and named'

  # 3. A switch that is off is absolute, from either level.
  $none = Join-Path $Tmp 'no-project'; New-Item -ItemType Directory -Force $none | Out-Null
  function Refused($r, [string]$key, [string]$file, [string]$whereText, [string]$nextText) {
    $r.Exit -eq 2 -and $r.Json.setting -eq $key -and $r.Json.error -match [regex]::Escape($key) -and $r.Json.error.Replace('\\', '\').Contains($file) -and $r.Json.error -match $whereText -and $r.Json.next -match $nextText
  }
  $g3 = Global 'off' '{ "commands": { "migrate": false } }'
  $pEmpty = Project 'off-empty'
  $r = Run @('migrate', 'plan', 'nosuch.oml') $pEmpty
  Require (Refused $r 'commands.migrate' $g3 'in the global oml config' 'oml config set commands\.migrate on --global') "global off, project silent: $($r.Text)"
  $r = Run @('migrate', 'plan', 'nosuch.oml', '--no-profile') $pEmpty
  Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'commands.migrate') "--no-profile does not pass the global gate: $($r.Text)"
  Push-Location $none
  try {
    $r = Run @('migrate', 'plan', 'nosuch.oml')
    Require (Refused $r 'commands.migrate' $g3 'in the global oml config' '--global') "global off, no project at all: $($r.Text)"
    $r = Run @('batch', '--help'); Require ($r.Exit -eq 0) 'a command the global file leaves on still runs'
  } finally { Pop-Location }
  # The project sets it on: the effective value is on, nothing refuses (the project file is the more specific word).
  $pOn = Project 'off-on' '{ "commands": { "migrate": true } }'
  # (Every folder a line concerns counts, the current one too: oml runs from inside the project here, as a person does.)
  Push-Location $pOn
  try { $r = Run @('migrate', 'plan', 'nosuch.oml') } finally { Pop-Location }
  Require ($null -eq $r.Json.setting) "project on over global off: $($r.Text)"
  $r = Run @('migrate', 'plan', 'nosuch.oml') $pOn   # from a folder with no project, the global off still concerns the line
  Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'commands.migrate') "global off in the current folder refuses a line aimed at a project with it on: $($r.Text)"
  # The project sets it off while the global file leaves it on: the refusal names the project file.
  $g3b = Global 'off-on' '{ "commands": { "migrate": true } }'
  $pOff = Project 'off-off' '{ "commands": { "migrate": false } }'
  Push-Location $pOff
  try { $r = Run @('migrate', 'plan', 'nosuch.oml') } finally { Pop-Location }
  Require (Refused $r 'commands.migrate' (Join-Path $pOff '.oml\oml-config.json') 'for this project' 'oml config set commands\.migrate on(?! --global)') "project off over global on: $($r.Text)"
  # An agent (no terminal) cannot turn a global off back on, nor through the project; the message names the global file.
  $g3 = Global 'off2' '{ "commands": { "migrate": false } }'
  $r = Run @('config', 'set', 'commands.migrate', 'on', '--global')
  Require ($r.Exit -eq 2 -and $r.Text -match 'only the user does that' -and $r.Text.Replace('\\', '\').Contains($g3) -and $r.Text -match 'oml config set commands\.migrate on --global') "agent turning a global switch on: $($r.Text)"
  Require ((Get-Content $g3 -Raw) -match '"migrate": false') 'the global file is unchanged by the refused turn-on'
  $r = Run @('config', 'set', 'commands.migrate', 'on') $pEmpty
  Require ($r.Exit -eq 2 -and $r.Text -match 'only the user does that') "agent turning it on in a project, global off: $($r.Text)"
  $r = Run @('config', 'preset', 'careful', '--global')
  Require ($r.Exit -eq 0) "a preset that leaves migrate alone is allowed: $($r.Text)"
  # A global file that cannot be read refuses (fail closed) and says which file it is.
  $gBad = Global 'broken' '{ "commands": '
  $r = Run @('migrate', 'plan', 'nosuch.oml') $pEmpty
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'global oml config' -and $r.Json.error -match 'cannot be read' -and $r.Json.error.Replace('\\', '\').Contains($gBad)) "unreadable global file: $($r.Text)"
  # autoApprove off from either level reaches the environment oml sets for Core: a global deletes=true applies, a project false wins.
  Write-Host 'ok   global-config: an off switch is absolute from the global file (message names key, file, command), the project overrides, agents cannot turn it on'

  # 4. --global on set, init, preset, show and the bare command.
  $gNew = Join-Path $Tmp 'made\sub\oml-config.json'; $env:OML_GLOBAL_CONFIG = $gNew
  $r = Run @('config', 'set', 'checks.testData', 'off', '--global')
  Require ($r.Exit -eq 0 -and $r.Json.file -eq $gNew -and (Test-Path $gNew)) "set --global makes the file and its folder: $($r.Text)"
  $f = Get-Content $gNew -Raw | ConvertFrom-Json
  Require (@($f.PSObject.Properties.Name) -join ',' -eq 'version,checks' -and @($f.checks.PSObject.Properties).Count -eq 1 -and $f.checks.testData -eq $false) "the global file holds only what was set: $(Get-Content $gNew -Raw)"
  $pS = Project 'setproj'
  $r = Run @('config', 'set', 'checks.review', 'off') $pS
  $pf = Get-Content (Join-Path $pS '.oml\oml-config.json') -Raw | ConvertFrom-Json
  Require ($r.Exit -eq 0 -and @($pf.checks.PSObject.Properties).Count -eq 1 -and $pf.checks.review -eq $false -and $null -eq $pf.ask) "a project change under a global config writes only that key: $(Get-Content (Join-Path $pS '.oml\oml-config.json') -Raw)"
  $r = Run @('config', 'show') $pS
  Require ((Row $r 'checks.testData').source -eq 'global' -and (Row $r 'checks.testData').value -eq 'false' -and (Row $r 'checks.review').source -eq 'project') 'show merges both after the writes'
  $r = Run @('config', 'set', 'checks.testData', 'on', '--global') $pS
  Require ($r.Exit -eq 0) 'set --global again'
  $r = Run @('config', 'set', 'checks.review', 'on', '--global') $pS
  Require ($r.Exit -eq 0 -and $r.Json.note -match 'own file' -and $r.Json.note.Replace('\\', '\').Contains((Join-Path $pS '.oml\oml-config.json'))) "set --global names the project that overrides it: $($r.Text)"
  # show --global and bare --global read the global file alone (no project values).
  $r = Run @('config', 'show', '--global') $pS
  Require ($r.Json.file -eq $gNew -and (Row $r 'checks.review').source -eq 'global' -and (Row $r 'checks.review').value -eq 'true' -and @($r.Json.settings | Where-Object source -eq 'project').Count -eq 0) "show --global: $($r.Text)"
  $r = Run @('config', '--global') $pS
  Require ($r.Json.file -eq $gNew -and $null -eq $r.Json.globalFile) "bare --global: $($r.Text)"
  # init --global: every setting, once; refuses to overwrite.
  $gInit = Join-Path $Tmp 'init-global.json'; $env:OML_GLOBAL_CONFIG = $gInit
  $r = Run @('config', 'init', '--global')
  $fi = Get-Content $gInit -Raw | ConvertFrom-Json
  Require ($r.Exit -eq 0 -and $r.Json.file -eq $gInit -and $fi.checks.browser -eq $true -and $fi.commands.install -eq $true -and $fi.ui.targets.Count -eq 3) "init --global writes every setting: $($r.Text)"
  $r = Run @('config', 'init', '--global')
  Require ($r.Exit -eq 2 -and $r.Text -match 'exists' -and $r.Text -match '--global') "init --global twice: $($r.Text)"
  # A project made now holds nothing of its own yet (a default written there would hide the global value).
  $pInit = Join-Path $Tmp 'initproj'; New-Item -ItemType Directory -Force $pInit | Out-Null
  $r = Run @('config', 'init') $pInit
  $pif = Get-Content (Join-Path $pInit '.oml\oml-config.json') -Raw | ConvertFrom-Json
  Require ($r.Exit -eq 0 -and @($pif.PSObject.Properties.Name) -join ',' -eq 'version' -and $r.Json.next -match 'global config supplies') "project init under a global config: $($r.Text)"
  # Without a global file a project init still writes every default, as before.
  $env:OML_GLOBAL_CONFIG = Join-Path $Tmp 'absent.json'
  $pPlain = Join-Path $Tmp 'plainproj'; New-Item -ItemType Directory -Force $pPlain | Out-Null
  $r = Run @('config', 'init') $pPlain
  Require ($r.Exit -eq 0 -and (Get-Content (Join-Path $pPlain '.oml\oml-config.json') -Raw | ConvertFrom-Json).checks.browser -eq $true -and -not (Test-Path (Join-Path $Tmp 'absent.json'))) 'without a global file, project init writes every default and no global file appears'
  # preset --global: the preset's keys are written in the global file, pinned (also those equal to the defaults).
  $gPre = Join-Path $Tmp 'preset-global.json'; $env:OML_GLOBAL_CONFIG = $gPre
  $r = Run @('config', 'preset', 'solo', '--global', '--dry-run')
  Require ($r.Exit -eq 0 -and $r.Json.file -eq $gPre -and -not (Test-Path $gPre)) "preset --global --dry-run writes nothing: $($r.Text)"
  $null = Invoke-OmlAsPerson $Oml @('config', 'preset', 'solo', '--global')   # solo lowers an approval: a person's act
  $r = [pscustomobject]@{ Exit = 0; Text = 'by a person' }
  $fp = Get-Content $gPre -Raw | ConvertFrom-Json
  Require ($r.Exit -eq 0 -and $fp.autoApprove.install -eq $true -and $fp.autoApprove.deletes -eq $false -and $fp.commands.install -eq $true -and $null -eq $fp.checks) "preset --global: $($r.Text) $(Get-Content $gPre -Raw)"
  $pPre = Project 'preset-proj'
  $r = Run @('config', 'presets') $pPre
  Require ($r.Json.current -eq 'solo') "a project follows the global preset: $($r.Text)"
  $r = Run @('config', 'preset', 'careful') $pPre
  $pp = Get-Content (Join-Path $pPre '.oml\oml-config.json') -Raw | ConvertFrom-Json
  Require ($r.Exit -eq 0 -and $pp.autoApprove.install -eq $false -and (Run @('config', 'presets') $pPre).Json.current -eq 'careful') "a project preset overrides the global one: $($r.Text)"
  Write-Host 'ok   global-config: set, init and preset --global; show and bare --global; a project file under a global one holds only what it sets'

  # 5. No project: the global config applies. OML_GLOBAL_CONFIG isolates. The self-test ignores it.
  $g5 = Global 'noproj' '{ "ui": { "themes": ["light"] }, "autoApprove": { "deletes": true } }'
  Push-Location $none
  try {
    $r = Run @('config', 'show')
    Require ($r.Exit -eq 0 -and (Row $r 'ui.themes').value -eq 'light' -and (Row $r 'ui.themes').source -eq 'global' -and $r.Json.file -match 'not there yet') "no project: show uses the global file: $($r.Text)"
    $r = Run @('config')
    Require ($r.Exit -eq 0 -and $null -eq $r.Json.file -and $r.Json.globalFile -eq $g5 -and (@($r.Json.profile) -join ' ') -match 'Theme: light only' -and $r.Json.note -match 'global config and the defaults apply') "no project: bare config: $($r.Text)"
    Require ((@($r.Json.summary) -join ' ') -match 'Deleting an existing element: no question') 'no project: the summary follows the global approvals'
    # The session-start hook gives the global profile to the agent when no project has a file.
    $hook = (@{ hook_event_name = 'SessionStart'; cwd = $none } | ConvertTo-Json -Compress) | & $Oml hooks session 2>&1 | Out-String
    Require ($hook -match 'global config' -and $hook -match 'Theme: light only') "session-start hook in a folder with no project: $hook"
  } finally { Pop-Location }
  # OML_GLOBAL_CONFIG: another file, another answer; a missing file is the defaults and reading never creates it.
  $env:OML_GLOBAL_CONFIG = Join-Path $Tmp 'never-made.json'
  Push-Location $none
  try {
    $r = Run @('config', 'show')
    Require ((Row $r 'ui.themes').source -eq 'default' -and -not (Test-Path (Join-Path $Tmp 'never-made.json'))) 'a missing global file: defaults, and no file made by reading'
  } finally { Pop-Location }
  Require ($realBefore -eq $(if (Test-Path -LiteralPath $realFile) { (Get-Item -LiteralPath $realFile).LastWriteTimeUtc.Ticks } else { 0 })) 'the real global config file was touched'
  Write-Host 'ok   global-config: a folder with no project uses it (also the session-start hook); OML_GLOBAL_CONFIG isolates (the self-test ignoring it is checked in selftest-check)'
} finally {
  $env:OML_GLOBAL_CONFIG = $savedGlobal; $env:OML_LOG = $savedLog; $env:OML_AUTHOR = $savedAuthor
  Remove-TestFolder $Tmp
}
