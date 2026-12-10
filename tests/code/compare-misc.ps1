# Runs `oml code demo`, `bench` and `agent` under the C# host and under the hidden `--host python` option and diffs the output.
# Time-varying parts (timings, temp paths, execution ids) are masked before the diff. Run by hand; needs a built oml.exe.
# The agent cases never leave 127.0.0.1: one has no endpoint configured (the error text), one points at a closed port.
param([string]$Oml = (Join-Path $PSScriptRoot '../../src/bin/Release/net10.0/oml.exe'))
$ErrorActionPreference = 'Stop'
$Oml = (Resolve-Path $Oml).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('cm-compare-misc-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work | Out-Null
$env:LOCALAPPDATA = Join-Path $work 'localappdata' # oml's maps and other state live below it, in oml-cli
New-Item -ItemType Directory -Path (Join-Path $env:LOCALAPPDATA 'oml-cli\maps'), (Join-Path $work '.oml') | Out-Null
# The project config of the scratch folder: no usage log, no warm worker (the nearest .oml/oml-config.json is the only one read).
Set-Content -Encoding utf8 (Join-Path $work '.oml\oml-config.json') '{ "usage.log": false, "performance.warm": false }'
Push-Location $work

function Mask([string]$text) {
    $t = $text -replace 'codemode-demo-[A-Za-z0-9_]+', 'codemode-demo-X'
    $t = $t -replace '"executionId": "[^"]*"', '"executionId": "ID"'
    $t = $t -replace '\bex_[0-9a-zA-Z_-]+', 'ID'
    $t = $t -replace '(?i)"?\w*(ms|Ms)"?: [0-9.]+', 'MS'
    $t = $t -replace '[0-9]+(\.[0-9]+)? ms', 'N ms'
    $t = $t -replace '"(duration_ms|durationMs|elapsedMs|timeMs)": [0-9.]+', '"$1": N'
    $t = $t -replace '[A-Za-z]:[\\/][^\s"]*(codemode-demo|Temp)[^\s"]*', 'PATH'
    return $t
}

function Invoke-Oml([string]$mode, [string[]]$arguments) {
    $host_ = if ($mode -eq 'python') { @('--host', 'python') } else { @() }
    $out = & $Oml code @host_ @arguments 2>&1 | Out-String
    $code = $LASTEXITCODE
    return [pscustomobject]@{ Code = $code; Text = (Mask $out) }
}

$cases = @(
    @{ Name = 'demo';              Args = @('demo') },
    @{ Name = 'demo --json';       Args = @('demo', '--json') },
    @{ Name = 'bench';             Args = @('bench') },
    @{ Name = 'bench --json';      Args = @('bench', '--json') },
    @{ Name = 'agent (no model)';  Args = @('agent', 'say hello') },
    @{ Name = 'agent --json (no model)'; Args = @('agent', '--json', 'say hello') }
)
$failed = 0
foreach ($c in $cases) {
    $cs = Invoke-Oml 'csharp' $c.Args
    $py = Invoke-Oml 'python' $c.Args
    # bench timings differ by nature: compare the layout with every number masked
    $a = $cs.Text -replace '[0-9]+(\.[0-9]+)?', '#'
    $b = $py.Text -replace '[0-9]+(\.[0-9]+)?', '#'
    if ($cs.Code -ne $py.Code -or $a -ne $b) {
        $failed++
        Write-Host ('DIFF  ' + $c.Name + ' (exit ' + $cs.Code + ' vs ' + $py.Code + ')')
        Compare-Object ($a -split "`n") ($b -split "`n") | Select-Object -First 20 | Out-String | Write-Host
    } else { Write-Host ('same  ' + $c.Name) }
}

# The agent against a closed port on 127.0.0.1 (no real network): the connection error and its hint.
$env:CODEMODE_BASE_URL = 'http://127.0.0.1:1/v1'
$env:CODEMODE_MODEL = 'fake'
$cs = Invoke-Oml 'csharp' @('agent', '--json', 'say hello')
$py = Invoke-Oml 'python' @('agent', '--json', 'say hello')
if ($cs.Code -ne $py.Code -or $cs.Text -ne $py.Text) { $failed++; Write-Host 'DIFF  agent closed port'; Write-Host $cs.Text; Write-Host $py.Text } else { Write-Host 'same  agent closed port' }
Remove-Item Env:CODEMODE_BASE_URL, Env:CODEMODE_MODEL

Pop-Location
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
if ($failed) { Write-Host "$failed case(s) differ"; exit 1 }
Write-Host 'all cases match'
