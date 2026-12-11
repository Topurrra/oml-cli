# Removed legacy/duplicate command names (census, stats, meta, header, expr, expression, api, model-types,
# widgets, widget-types, setup, explorer-menu, run, evolve, library, outsystems-docs, warn, explain-warning,
# dif, show-change, qa, recipes, templates, selftest, mock, log, team-rules, company-skills) are gone and exit 2;
# their canonical forms work and appear in help/search. Needs no network. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'aliases'
try {
function Require($condition, $message) { if (-not $condition) { throw "aliases: $message" } }
$dir = Join-Path $Tmp ('aliases-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $dir | Out-Null
$removed = @(
  'census', 'stats', 'meta', 'header', 'expr', 'expression', 'api', 'model-types', 'widgets', 'widget-types',
  'setup', 'explorer-menu', 'run', 'evolve', 'library', 'outsystems-docs', 'warn', 'explain-warning',
  'dif', 'show-change', 'qa', 'recipes', 'templates', 'selftest', 'mock', 'log', 'team-rules', 'company-skills'
)
function Call([string[]]$a) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $out = & $Oml @a 2>&1 } finally { $ErrorActionPreference = $prev }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = (($out | ForEach-Object { "$_" }) -join "`n") }
}
try {
  $mod = Join-Path $dir 'Alias.oml'
  & $Oml new $mod --name Alias --kind CrossDevice | Out-Null
  Require ($LASTEXITCODE -eq 0) 'could not build the test module'

  # 1. Removed command names exit 2 as unknown commands.
  foreach ($old in $removed) {
    $r = Call @($old)
    Require ($r.Exit -eq 2 -and $r.Text -match 'Unknown command') "removed command '$old' did not fail as unknown: exit $($r.Exit) $($r.Text)"
  }
  Write-Host "ok   aliases: all $($removed.Count) removed command names exit 2 as unknown"

  # 2. Canonical forms work.
  foreach ($cmd in @(
    @('spec', 'expr', '1+1'),
    @('doc', 'warning', 'NoErrorHandlingInFlow'),
    @('doc', 'library', 'status'),
    @('doc', 'recipes'),
    @('inspect', $mod, '--header'),
    @('inspect', $mod, '--stats'),
    @('spec', 'model-types'),
    @('spec', 'widget-types'),
    @('new', '--templates'),
    @('learn', '--help'),
    @('browser', '--help'),
    @('test', 'bdd', '--help'),
    @('menu', 'explorer', '--help'),
    @('dashboard', '--change', '--help'),
    @('map', 'mock', '--help')
  )) {
    $r = Call $cmd
    Require ($r.Exit -eq 0) "canonical command 'oml $($cmd -join ' ')' exited $($r.Exit): $($r.Text)"
  }
  Write-Host 'ok   aliases: canonical forms work'

  # 3. No removed name in help, full help or search entries.
  $overview = (Call @('--help')).Text
  $full = (Call @('help', '--all')).Text
  foreach ($text in $overview, $full) {
    foreach ($old in $removed) { Require ($text -notmatch "\boml $old\b(?![-\w])") "help text mentions 'oml $old'" }
    Require ($text -notmatch 'oml test scaffold') "help text mentions 'oml test scaffold'"
  }
  $ids = @((Call @('doc', '--search-list')).Text -split "`n" | Where-Object { $_ -like 'command:*' } | ForEach-Object { ($_ -split "`t")[0] -replace '~\d+$', '' })
  Require ($ids.Count -ge 30) "the search lists $($ids.Count) command entries"
  foreach ($old in $removed) { Require ($ids -notcontains "command:$old") "the search has an entry for removed name '$old'" }
  foreach ($new in 'inspect --stats', 'inspect --header', 'spec expr', 'doc library', 'skills') { Require ($ids -contains "command:$new") "the search has no entry for '$new'" }
  Write-Host 'ok   aliases: no removed name in oml --help, oml help --all or the search entries'
} finally { }
} finally { Remove-TestWorkFolder $Tmp }
