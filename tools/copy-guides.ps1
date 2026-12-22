# Both Windows ZIPs use the same offline links. Only the named public guides belong in a package.
param([Parameter(Mandatory)][string]$Destination, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$docs = Join-Path $Destination 'docs'
$user = New-Item -ItemType Directory -Force (Join-Path $docs 'user')
foreach ($guide in @(
    'README', 'analyst', 'architecture', 'change-a-module', 'checks-and-reviews', 'code-mode', 'config-and-gates',
    'dashboard-and-menu', 'getting-started', 'install', 'mcp-vs-cli', 'memory', 'migration', 'read-a-module',
    'running-app-and-tests', 'saving-tokens', 'search-and-parser', 'service-studio', 'spec-kit-sdd', 'troubleshooting'
)) {
    Copy-Item -LiteralPath (Join-Path $root "docs/user/$guide.md") -Destination $user.FullName
}
Copy-Item -LiteralPath (Join-Path $root 'SECURITY.md') -Destination $Destination
Copy-Item -LiteralPath (Join-Path $root 'docs/dashboard.png') -Destination $docs

# The maintainer and benchmark sources stay in the tagged repository.
$source = "https://github.com/Topurrra/oml-cli/blob/v$Version/"
$readme = Get-Content -Raw -LiteralPath (Join-Path $root 'README.md')
foreach ($path in 'docs/tech/README.md', 'docs/ARCHITECTURE.md', 'CONTRIBUTING.md') {
    $readme = $readme.Replace("]($path)", "]($source$path)")
}
Set-Content -LiteralPath (Join-Path $Destination 'README.md') -Value $readme -Encoding utf8NoBOM -NoNewline

# Keep the original top-level filenames for existing bookmarks.
foreach ($name in 'oml-full.md', 'BENCHMARKS.md', 'INSTRUCTION.md') {
    $text = Get-Content -Raw -LiteralPath (Join-Path $root "docs/$name")
    $text = $text.Replace('](../tests/', "]($($source)tests/")
    Set-Content -LiteralPath (Join-Path $docs $name) -Value $text -Encoding utf8NoBOM -NoNewline
    $flat = $text.Replace('](../', '](').Replace('](user/', '](docs/user/').Replace('](dashboard.png)', '](docs/dashboard.png)')
    Set-Content -LiteralPath (Join-Path $Destination $name) -Value $flat -Encoding utf8NoBOM -NoNewline
}
