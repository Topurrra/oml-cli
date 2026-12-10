# The code is formatted the way .editorconfig says: `dotnet format whitespace` and `dotnet format style` find nothing to change
# in oml-cli.slnx. src/OmlCodeMode (the vendored runtime) keeps the style of its own repository and is left out. Needs the .NET SDK
# that global.json names; builds nothing (the regress run built src first, which restored every project).
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Push-Location $repo
try {
  foreach ($subcommand in 'whitespace', 'style') {
    $found = @(& dotnet format $subcommand oml-cli.slnx --verify-no-changes --no-restore --exclude src/OmlCodeMode/ --verbosity minimal 2>&1 | ForEach-Object { "$_" })
    if ($LASTEXITCODE -ne 0) {
      $lines = @($found | ForEach-Object { $_.Replace($repo + [IO.Path]::DirectorySeparatorChar, '') -replace ' \[[^\]]*\]$', '' })
      $shown = @($lines | Select-Object -First 12)
      throw ("dotnet format $subcommand would change $($lines.Count) place(s):`n  " + ($shown -join "`n  ") + $(if ($lines.Count -gt $shown.Count) { "`n  ..." }) +
        "`nFix: dotnet format $subcommand oml-cli.slnx --exclude src/OmlCodeMode/")
    }
  }
  Write-Host "ok   format-check: whitespace and style are as .editorconfig says"
}
finally { Pop-Location }
