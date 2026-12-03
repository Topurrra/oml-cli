<#
.SYNOPSIS
    Local speed and size measurements for oml: wall time per command and the size of what an agent reads. No model
    calls, no cost, no Service Studio window; it never changes a module you own (it builds its own fixtures).

.DESCRIPTION
    Builds fixtures in a new folder under -Work (default: a temp folder): a blank CrossDevice module, a module made by
    `oml apply` of tests/logic.json and tests/queries.json (small), a big one (-N entities, structures, server actions and
    screens from gen-big-spec.py), and a folder of six modules with findings for `oml check`.
    Then it runs the commands an agent runs most, -Repeat times each, and prints a table: median milliseconds, output
    bytes and an estimate of tokens (words and punctuation marks; not a model's tokenizer, so compare two runs of this
    script, not the number against a price list).

    Run it before and after a change and keep the two tables. A change is kept only when a row improves and none gets worse.

.EXAMPLE
    pwsh -NoProfile -File tests/bench/speed.ps1 -Oml src\bin\Release\net10.0\oml.exe -N 60
#>
[CmdletBinding()]
param(
    [string]$Oml = 'oml',
    [int]$N = 60,
    [int]$Repeat = 3,
    [string]$Work = (Join-Path ([IO.Path]::GetTempPath()) ("oml-speed-" + [Guid]::NewGuid().ToString('N').Substring(0, 8)))
)
$ErrorActionPreference = 'Stop'
$tests = Split-Path $PSScriptRoot -Parent
New-Item -ItemType Directory -Force $Work | Out-Null
$many = Join-Path $Work 'many'
New-Item -ItemType Directory -Force $many | Out-Null

function Run([string[]]$cliArgs) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $text = (& $Oml @cliArgs 2>&1) -join "`n"
    $sw.Stop()
    [pscustomobject]@{ Ms = $sw.ElapsedMilliseconds; Text = $text }
}
function Tokens([string]$text) { ([regex]::Matches($text, '\w+|[^\w\s]')).Count }

# Fixtures.
$blank = Join-Path $Work 'blank.oml'
& $Oml new $blank --kind CrossDevice --name SpeedSmall | Out-Null
$small1 = Join-Path $Work 'small1.oml'; $small = Join-Path $Work 'small.oml'
& $Oml apply $blank (Join-Path $tests 'logic.json') $small1 | Out-Null
& $Oml apply $small1 (Join-Path $tests 'queries.json') $small | Out-Null
$bigSpec = Join-Path $Work 'big.json'
python (Join-Path $PSScriptRoot 'gen-big-spec.py') $N $bigSpec
$bigBlank = Join-Path $Work 'big-blank.oml'; $big = Join-Path $Work 'big.oml'
& $Oml new $bigBlank --kind CrossDevice --name SpeedBig | Out-Null
$applyBig = Run @('apply', $bigBlank, $bigSpec, $big, '--timings')
for ($i = 1; $i -le 6; $i++) {
    $b = Join-Path $many "b$i.oml"; $o = Join-Path $many "o$i.oml"
    & $Oml new $b --kind CrossDevice --name "Many$i" | Out-Null
    & $Oml apply $b (Join-Path $tests 'check-bad.json') $o | Out-Null
    Remove-Item $b
}

$rows = @(
    @{ n = 'describe screen (small)';  a = @('describe', $small, 'Orders') },
    @{ n = 'inspect (small)';          a = @('inspect', $small) },
    @{ n = 'inspect --own (small)';    a = @('inspect', $small, '--own') },
    @{ n = 'inspect (big)';            a = @('inspect', $big) },
    @{ n = 'check (small)';            a = @('check', $small) },
    @{ n = 'check (big)';              a = @('check', $big) },
    @{ n = 'check 6 modules';          a = @('check', '--in', $many) },
    @{ n = 'check 6 modules --flat';   a = @('check', '--in', $many, '--flat') },
    @{ n = 'validate (big)';           a = @('validate', $big) },
    @{ n = 'tree screen (small)';      a = @('tree', $small, 'Orders') },
    @{ n = 'find (big)';               a = @('find', $big, 'Ent3') }
)
$table = foreach ($row in $rows) {
    $runs = 1..$Repeat | ForEach-Object { Run $row.a }
    $ms = ($runs.Ms | Sort-Object)[[int][math]::Floor($runs.Count / 2)]
    [pscustomobject]@{ Command = $row.n; Ms = $ms; Bytes = $runs[0].Text.Length; Tokens = (Tokens $runs[0].Text) }
}
$table | Format-Table -AutoSize
$phases = if ($applyBig.Text -match '"timings":(\{[^}]*\})') { $Matches[1] | ConvertFrom-Json } else { $null }
"apply of $N entities, structures, server actions and screens: $($applyBig.Ms) ms, $($applyBig.Text.Length) bytes, $(Tokens $applyBig.Text) tokens"
if ($phases) { $phases.PSObject.Properties | Where-Object { $_.Value -ge 50 } | ForEach-Object { '  {0,-26} {1} ms' -f $_.Name, $_.Value } }
"fixtures: $Work"
