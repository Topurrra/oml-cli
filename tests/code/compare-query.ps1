# Runs `oml code search|describe|prompt|instructions|config` under both hosts (the C# host in src/CodeHost/Host.Query.cs
# and the Python host, the hidden option --host python) in a scratch project and compares stdout, stderr and the exit code.
#
#   pwsh tests/code/compare-query.ps1 -Oml <path to oml.exe> -Project <scratch folder>
#
# The scratch folder is where oml finds .oml/codemode.json (it may be empty). It needs a completed execution only for the
# snippet cases, which are skipped when `oml code executions` lists none. LOCALAPPDATA is pointed into the folder, and its .oml/oml-config.json (written if missing) turns the usage log and the warm worker off.
# The C# run gets a PATH with no Python on it, so a command that this host hands to Python shows up as FELLBACK instead
# of passing by being answered twice by Python. Exit code 0: every case matched or fell back.
param(
    [Parameter(Mandatory)] [string] $Oml,
    [Parameter(Mandatory)] [string] $Project
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $Project, "$Project/localappdata/oml-cli/maps", "$Project/.oml" | Out-Null
$env:LOCALAPPDATA = (Resolve-Path "$Project/localappdata").Path # oml's maps and other state live below it, in oml-cli
# No usage log and no warm worker in the scratch project; an oml-config.json that is already there is left as it is.
if (-not (Test-Path "$Project/.oml/oml-config.json")) {
    Set-Content -Encoding utf8 "$Project/.oml/oml-config.json" '{ "usage.log": false, "performance.warm": false }'
}

$cases = @(
    'config', 'config --json',
    'prompt', 'prompt --json',
    'instructions', 'instructions --json', 'instructions --mcp', 'instructions --mcp --json',
    'search', 'search --json', 'search order', 'search order --json', 'search inspect --limit 2',
    'search x --limit 0 --json', 'search --limit=3 --json', 'search --full --json', 'search --describe --json',
    'search --namespace oml', 'search --namespace oml --json', 'search --namespace oml --full --json',
    'search --namespace oml --describe --json', 'search --namespace helpers', 'search --namespace helpers --json',
    'search --namespace nope --json',
    'describe oml', 'describe oml --json', 'describe oml.read', 'describe oml.read --json', 'describe oml.read --compact --json',
    'describe oml.nope --json', 'describe nope --json', 'describe helpers --json', 'describe helpers.oml --json',
    'describe snippet:nope --json',
    # handed to Python by design: the output must still be the same
    'search --daemon', 'describe oml.read --daemon', 'search a b', 'describe', 'config extra', 'prompt --foo', 'search --lim 3'
)

function Invoke-Oml([string[]] $Arguments, [hashtable] $Env, [bool] $Python = $false) {
    $out = New-TemporaryFile; $err = New-TemporaryFile
    $saved = @{}
    foreach ($k in $Env.Keys) { $saved[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, $Env[$k]) }
    try {
        Push-Location $Project
        $p = Start-Process -FilePath $Oml -ArgumentList (@('code') + $(if ($Python) { @('--host', 'python') } else { @() }) + $Arguments) -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $out.FullName -RedirectStandardError $err.FullName
        Pop-Location
        [pscustomobject]@{
            Out = [IO.File]::ReadAllText($out.FullName); Err = [IO.File]::ReadAllText($err.FullName); Exit = $p.ExitCode
        }
    } finally {
        foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) }
        Remove-Item $out.FullName, $err.FullName -ErrorAction SilentlyContinue
    }
}

# PATH with no Python on it (an empty folder): the C# run cannot hand a command to Python.
$noPythonPath = (New-Item -ItemType Directory -Force -Path "$Project/no-python").FullName
$same = 0; $fell = 0; $diff = 0
foreach ($case in $cases) {
    $words = $case -split ' '
    $python = Invoke-Oml $words @{} $true
    $native = Invoke-Oml $words @{ PATH = $noPythonPath }
    if ($native.Out + $native.Err -match 'PythonNotFound') {
        $fell++; Write-Host "FELLBACK  $case"; continue
    }
    # The config file a run shows lists the environment names of the run before it (each run rewrites it), so the name
    # this test sets (PATH) differs by case order, not by host: it is taken out of both outputs.
    foreach ($run in $python, $native) {
        foreach ($var in 'PATH') {
            $run.Out = $run.Out -replace ('"' + $var + '": "\$\{' + $var + '\}",( |\r?\n[ ]*)'), ''
            $run.Out = $run.Out -replace (',(\r?\n[ ]*| )"' + $var + '": "\$\{' + $var + '\}"'), ''
        }
    }
    if ($python.Out -ceq $native.Out -and $python.Err -ceq $native.Err -and $python.Exit -eq $native.Exit) {
        $same++; Write-Host "SAME      $case"
    } else {
        $diff++; Write-Host "DIFF      $case  (python exit $($python.Exit), native exit $($native.Exit))"
        if ($env:OML_COMPARE_DUMP) { # both outputs whole, to diff by hand
            $name = $case -replace '[^\w-]+', '_'
            [IO.File]::WriteAllText((Join-Path $env:OML_COMPARE_DUMP "$name.python.txt"), $python.Out + "`n--- stderr`n" + $python.Err)
            [IO.File]::WriteAllText((Join-Path $env:OML_COMPARE_DUMP "$name.native.txt"), $native.Out + "`n--- stderr`n" + $native.Err)
        }
        foreach ($stream in 'Out', 'Err') {
            if ($python.$stream -cne $native.$stream) {
                Write-Host "  $stream python: $($python.$stream.Substring(0, [Math]::Min(400, $python.$stream.Length)))"
                Write-Host "  $stream native: $($native.$stream.Substring(0, [Math]::Min(400, $native.$stream.Length)))"
            }
        }
    }
}
Write-Host "same $same, handed to Python $fell, different $diff"
exit ($diff -gt 0 ? 1 : 0)
