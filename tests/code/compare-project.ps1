# Compares `oml code doctor | init | prune | snippet` under the C# host and the Python host (the hidden option --host python):
# stdout, stderr, exit code, and for init the file it wrote. Time, id and path fields are masked.
#
#   pwsh tests/code/compare-project.ps1 -Oml <path to oml.exe> -Scratch <empty or scratch folder> [-Only init,snippet]
#
# The scratch folder gets a template project (a .git folder, a server list that starts oml's own `oml mcp`, one finished
# execution); before every case each host gets a fresh copy of it at the same path, so the output of both is comparable.
# It starts no window and reads nothing outside the scratch folder; LOCALAPPDATA points into it and the template's own .oml/oml-config.json turns the usage log and the warm worker off. Needs Python 3.9+
# (oml code finds it). Exit code: 0 when every case matches, 1 otherwise.
param(
    [Parameter(Mandatory)] [string] $Oml,
    [Parameter(Mandatory)] [string] $Scratch,
    [string[]] $Only = @()
)
$ErrorActionPreference = 'Stop'
$Oml = (Resolve-Path $Oml).Path
New-Item -ItemType Directory -Force $Scratch | Out-Null
$Scratch = (Resolve-Path $Scratch).Path
$template = Join-Path $Scratch 'template'
$work = Join-Path $Scratch 'project'
$env:LOCALAPPDATA = Join-Path $Scratch 'localappdata' # oml's maps and other state live below it, in oml-cli
New-Item -ItemType Directory -Force (Join-Path $env:LOCALAPPDATA 'oml-cli\maps') | Out-Null

function Invoke-Oml([string[]] $Arguments, [bool] $PythonHost, [string] $Folder) {
    $start = [System.Diagnostics.ProcessStartInfo]::new($Oml)
    $start.WorkingDirectory = $Folder
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.UseShellExecute = $false
    # The Python host is chosen by the hidden option --host python, right after `code`.
    if ($PythonHost) { $Arguments = @($Arguments[0], '--host', 'python') + @($Arguments | Select-Object -Skip 1) }
    foreach ($a in $Arguments) { $start.ArgumentList.Add($a) }
    $p = [System.Diagnostics.Process]::Start($start)
    $err = $p.StandardError.ReadToEndAsync()
    $out = $p.StandardOutput.ReadToEnd()
    $p.WaitForExit()
    [pscustomobject]@{ Out = $out; Err = $err.Result; Exit = $p.ExitCode }
}

function Reset-Project {
    if (Test-Path $work) { Remove-Item -Recurse -Force $work }
    Copy-Item -Recurse $template $work
}

# Everything that differs between two runs for a reason that is not a difference of the hosts.
function Hide([string] $Text) {
    $t = $Text -replace 'ex_[0-9]{8}T?[0-9]+_[0-9a-f]+', 'ex_ID'
    $t = $t -replace '"seconds": [0-9.]+', '"seconds": N'
    $t = $t -replace '\d+(\.\d+)?s\b', 'Ns'
    $t = $t -replace '"savedAt": "[^"]+"', '"savedAt": "T"'
    $t = $t -replace '\\\\', '/' -replace '\\', '/'
    $t -replace '\r\n', "`n"
}

$cases = [ordered]@{}
# name = arguments (a case may name a setup step by prefixing "setup:" in the list below)
$cases['doctor'] = @('code', 'doctor')
$cases['doctor-json'] = @('code', 'doctor', '--json')
$cases['doctor-refresh'] = @('code', 'doctor', '--refresh', '--json')
$cases['init-exists'] = @('code', 'init')
$cases['init-exists-json'] = @('code', 'init', '--json')
$cases['init-force'] = @('code', 'init', '--force')
$cases['init-force-json'] = @('code', 'init', '--force', '--json')
$cases['init-out'] = @('code', 'init', '--out', 'other/cm.json', '--work-dir', 'agent/work')
$cases['init-from-missing'] = @('code', 'init', '--from', 'nope.json', '--force')
$cases['init-from-list'] = @('code', 'init', '--from', 'servers.json', '--force', '--json')
$cases['init-from-bad'] = @('code', 'init', '--from', 'bad.json', '--force', '--json')
$cases['init-from-empty'] = @('code', 'init', '--from', 'empty.json', '--force')
$cases['snippet-list-empty'] = @('code', 'snippet', 'list')
$cases['snippet-list-empty-json'] = @('code', 'snippet', 'list', '--json')
$cases['snippet-save'] = @('code', 'snippet', 'save', 'one', '--from', 'last', '--description', 'first')
$cases['snippet-save-json'] = @('code', 'snippet', 'save', 'one', '--from', 'last', '--description', 'first', '--json')
$cases['snippet-save-noname'] = @('code', 'snippet', 'save', '--from', 'last', '--json')
$cases['snippet-save-badname'] = @('code', 'snippet', 'save', 'Bad-Name', '--from', 'last', '--json')
$cases['snippet-save-missing'] = @('code', 'snippet', 'save', 'one', '--from', 'ex_nothing', '--json')
$cases['snippet-delete-noname'] = @('code', 'snippet', 'delete', '--json')
$cases['snippet-delete-missing'] = @('code', 'snippet', 'delete', 'gone', '--json')
$cases['snippet-bad-action'] = @('code', 'snippet', 'frob')
$cases['prune-dry'] = @('code', 'prune', '--dry-run')
$cases['prune-dry-json'] = @('code', 'prune', '--dry-run', '--json')
$cases['prune-keep-none'] = @('code', 'prune', '--max-executions', '1', '--older-than', '0', '--json')
$cases['prune-all'] = @('code', 'prune', '--older-than', '0.000001', '--json')
$cases['prune-negative'] = @('code', 'prune', '--older-than', '-1', '--json')
$cases['prune-bad'] = @('code', 'prune', '--older-than', 'soon')

# Cases that need a state before them: a list of arguments run first, on the same host.
$before = @{
    'snippet-save-json' = @(); 'snippet-delete-missing' = @()
}
# After the case, the same listing and the files, so a write is compared too.
$after = @{
    'snippet-save' = @('code', 'snippet', 'list', '--json'); 'snippet-save-json' = @('code', 'snippet', 'list', '--json')
    'prune-keep-none' = @('code', 'executions', '--json'); 'prune-all' = @('code', 'executions', '--json')
}

# The template: a git folder, a server list, a .gitignore, one finished execution (and a second one a day older).
if (Test-Path $template) { Remove-Item -Recurse -Force $template }
New-Item -ItemType Directory -Force (Join-Path $template '.git'), (Join-Path $template 'other'), (Join-Path $template '.oml') | Out-Null
# The project config: no usage log, no warm worker (the nearest .oml/oml-config.json is the only one read).
Set-Content -Encoding utf8 (Join-Path $template '.oml/oml-config.json') '{ "usage.log": false, "performance.warm": false }'
$omlJson = $Oml.Replace('\', '/')
$servers = @{ mcpServers = [ordered]@{ oml = @{ command = $omlJson; args = @('mcp') }; secret = @{ command = $omlJson; args = @('mcp'); env = @{ API_TOKEN = 'abc123abc123abc123' } } } } | ConvertTo-Json -Depth 6
Set-Content -Encoding utf8 (Join-Path $template '.mcp.json') $servers
Set-Content -Encoding utf8 (Join-Path $template 'servers.json') (@{ mcpServers = @{ 'my server' = @{ command = $omlJson; args = @('mcp') } } } | ConvertTo-Json -Depth 6)
Set-Content -Encoding utf8 (Join-Path $template 'bad.json') '{ nope'
Set-Content -Encoding utf8 (Join-Path $template 'empty.json') '{"mcpServers": {"x": {"disabled": true}}}'
Set-Content -Encoding utf8 (Join-Path $template '.gitignore') "node_modules/`n"
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
Copy-Item -Recurse $template $work
$setup = Invoke-Oml @('code', 'init', '--json') $true $work
Write-Host ("template init: exit {0}" -f $setup.Exit)
$one = Invoke-Oml @('code', 'run', '1 + 1', '--json') $false $work
$two = Invoke-Oml @('code', 'run', 'print("hello")', '--json') $false $work
Write-Host ("template runs: exit {0} {1}" -f $one.Exit, $two.Exit)
Remove-Item -Recurse -Force $template
Copy-Item -Recurse $work $template

$bad = 0
foreach ($name in $cases.Keys) {
    if ($Only.Count -gt 0 -and -not ($Only | Where-Object { $name -like "$_*" })) { continue }
    $results = @{}
    foreach ($hostName in 'cs', 'py') {
        Reset-Project
        $r = Invoke-Oml $cases[$name] ($hostName -eq 'py') $work
        $extra = ''
        if ($after.ContainsKey($name)) { $x = Invoke-Oml $after[$name] ($hostName -eq 'py') $work; $extra = $x.Out + $x.Err }
        $files = ''
        foreach ($f in '.oml/codemode.json', 'other/cm.json', '.gitignore') {
            $path = Join-Path $work $f
            if (Test-Path $path) { $files += "--- $f`n" + [IO.File]::ReadAllText($path) }
        }
        $results[$hostName] = [pscustomobject]@{ Out = Hide $r.Out; Err = Hide $r.Err; Exit = $r.Exit; Extra = Hide $extra; Files = Hide $files }
    }
    $same = $true
    foreach ($field in 'Out', 'Err', 'Exit', 'Extra', 'Files') {
        if ($results['cs'].$field -ne $results['py'].$field) {
            $same = $false
            Write-Host ("DIFF  {0}  [{1}]" -f $name, $field) -ForegroundColor Red
            Write-Host ("  cs: " + ($results['cs'].$field -replace "`n", "`n      "))
            Write-Host ("  py: " + ($results['py'].$field -replace "`n", "`n      "))
        }
    }
    if ($same) { Write-Host ("same  {0}" -f $name) -ForegroundColor Green } else { $bad++ }
}
Write-Host ("{0} case(s) differ" -f $bad)
exit ([int]($bad -gt 0))
