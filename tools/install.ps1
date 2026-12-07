#requires -Version 5.1
<#
.SYNOPSIS
  Installs oml from this test package for the current user, and says how to use it as a plugin.
.DESCRIPTION
  Run it from the unzipped package folder (it sits next to the oml and plugin folders):
    powershell -ExecutionPolicy Bypass -File .\install.ps1 -DryRun     # prints every step, changes nothing
    powershell -ExecutionPolicy Bypass -File .\install.ps1             # installs
  What it does, in this order:
    1. checks the .NET 10 runtime (oml needs it) and says how to get it when it is missing
    2. copies oml\ to -Target (default %LOCALAPPDATA%\Programs\oml) and the plugin folder to <Target>\plugin
    3. adds -Target to the USER Path when it is not there (-NoPath skips this)
    4. prints the commands that register the plugin in Claude Code and GitHub Copilot; with -RegisterPlugin it runs them
       after copying every config file it may touch to <Target>\backup-<time>
  Safe to run twice: a second run copies over the same files and finds the Path entry already there. A -Target that holds
  other files and was not made by this script is refused.
#>
[CmdletBinding()]
param(
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\oml'),
    [switch]$NoPath,
    [switch]$RegisterPlugin,
    [switch]$DryRun,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'
$dry = $DryRun.IsPresent -or $WhatIf.IsPresent
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$source = Join-Path $here 'oml'
$pluginSource = Join-Path $here 'plugin'
$Target = [IO.Path]::GetFullPath($Target)
$marker = Join-Path $Target '.oml-test-install'
$problems = New-Object System.Collections.Generic.List[string]

function Say([string]$text) { Write-Host $text }
function Step([string]$text) { if ($dry) { Write-Host "[dry-run] would: $text" } else { Write-Host $text } }
function Quote([string]$p) { if ($p -match '\s') { '"' + $p + '"' } else { $p } }

if (-not (Test-Path -LiteralPath (Join-Path $source 'oml.exe') -PathType Leaf)) {
    Write-Error "oml\oml.exe was not found next to install.ps1 ($here). Run this script from the unzipped package folder."
    exit 1
}
if ($dry) { Say "Dry run: nothing is changed. Target: $Target" }

# 1. The .NET runtime. oml targets .NET 10 and runs on a newer major too.
$runtimeOk = $false
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnet) {
    $runtimes = @(& dotnet --list-runtimes 2>$null | Where-Object { $_ -match '^Microsoft\.NETCore\.App (\d+)\.' })
    foreach ($line in $runtimes) { if ($line -match '^Microsoft\.NETCore\.App (\d+)\.' -and [int]$Matches[1] -ge 10) { $runtimeOk = $true } }
}
if ($runtimeOk) { Say 'The .NET 10 runtime is installed.' }
else {
    $problems.Add('The .NET 10 runtime is missing: oml will not start until it is installed.')
    Say 'The .NET 10 runtime (Microsoft.NETCore.App 10) was not found. oml needs it. Install it with one command:'
    Say '    winget install Microsoft.DotNet.Runtime.10'
    Say '  or download ".NET Runtime 10, Windows x64" from https://dotnet.microsoft.com/download/dotnet/10.0 and run it. Then open a new terminal and run: dotnet --list-runtimes'
}

# 2. The copy. Without a marker a folder that holds anything is somebody's: refused.
$exists = Test-Path -LiteralPath $Target
if ($exists -and -not (Test-Path -LiteralPath $marker) -and @(Get-ChildItem -LiteralPath $Target -Force).Count -gt 0) {
    Write-Error "$Target is not empty and was not made by this script. Pass another -Target, or empty that folder."
    exit 1
}
$again = $exists -and (Test-Path -LiteralPath $marker)
Step ("copy $source to $Target" + $(if ($again) { ' (already installed: copies over the same files)' } else { '' }))
Step "copy $pluginSource to $(Join-Path $Target 'plugin')"
if (-not $dry) {
    try {
        New-Item -ItemType Directory -Force -Path $Target | Out-Null
        Copy-Item -Path (Join-Path $source '*') -Destination $Target -Recurse -Force
        if (Test-Path -LiteralPath $pluginSource) { Copy-Item -LiteralPath $pluginSource -Destination $Target -Recurse -Force }
        Set-Content -LiteralPath $marker -Value ('oml test install ' + (Get-Date -Format 's')) -Encoding ASCII
    }
    catch {
        Write-Error "The copy failed: $($_.Exception.Message) If oml is in use (a Claude Code or Copilot session with the oml plugin is open), close it and run this script again."
        exit 1
    }
    Say "Copied oml to $Target"
}

# 3. The user Path, through the registry so a Path with %VARIABLES% keeps them (Environment.SetEnvironmentVariable would flatten it).
function Test-OnPath([string]$Folder, [string]$PathValue) {
    foreach ($entry in ($PathValue -split ';')) {
        if (-not $entry.Trim()) { continue }
        $expanded = [Environment]::ExpandEnvironmentVariables($entry.Trim()).TrimEnd('\')
        if ([string]::Equals($expanded, $Folder.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}
if ($NoPath) { Say ('Path: skipped (-NoPath). Add the folder yourself, or call oml by its full path: ' + (Join-Path $Target 'oml.exe')) }
else {
    $key = $null
    try {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
        $current = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if (Test-OnPath $Target $current) { Say "Path: $Target is already on your user Path." }
        else {
            Step "add $Target to your user Path (the old value is saved to $(Join-Path $Target 'path-backup.txt'))"
            if (-not $dry) {
                Set-Content -LiteralPath (Join-Path $Target 'path-backup.txt') -Value $current -Encoding UTF8
                $new = if ($current.Trim()) { $current.TrimEnd(';') + ';' + $Target } else { $Target }
                $key.SetValue('Path', $new, [Microsoft.Win32.RegistryValueKind]::ExpandString)
                # Tell running programs the environment changed (new terminals then see it).
                Add-Type -Namespace OmlInstall -Name Native -MemberDefinition '[DllImport("user32.dll", SetLastError=true, CharSet=CharSet.Auto)] public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);'
                $r = [UIntPtr]::Zero
                [void][OmlInstall.Native]::SendMessageTimeout([IntPtr]0xffff, 0x1A, [UIntPtr]::Zero, 'Environment', 2, 2000, [ref]$r)
                Say "Path: added $Target. Open a new terminal to use oml."
            }
        }
    }
    finally { if ($key) { $key.Close() } }
}
if (-not $dry) { if (-not (Test-OnPath $Target $env:PATH)) { $env:PATH = $Target + ';' + $env:PATH } }

# 4. The plugin: the commands for both tools, and with -RegisterPlugin the running of them.
$market = Join-Path $Target 'plugin'
$pluginDir = Join-Path $market 'oml'
$marketName = 'oml-local'
$claudeCmds = @("claude plugin marketplace add $(Quote $market)", "claude plugin install oml@$marketName")
$copilotCmds = @("copilot plugin marketplace add $(Quote $market)", "copilot plugin install oml@$marketName")
Say ''
Say 'Plugin commands (oml must be on PATH in a new terminal):'
Say '  Claude Code:'; foreach ($c in $claudeCmds) { Say "    $c" }
Say "    (or, for one session without installing: claude --plugin-dir $(Quote $pluginDir))"
Say '  GitHub Copilot CLI:'; foreach ($c in $copilotCmds) { Say "    $c" }
Say "    (or straight from the folder: copilot plugin install $(Quote $pluginDir))"
if ($RegisterPlugin) {
    $home1 = $env:USERPROFILE
    $configs = @(
        (Join-Path $home1 '.claude\settings.json'), (Join-Path $home1 '.claude\plugins\known_marketplaces.json'), (Join-Path $home1 '.claude\plugins\installed_plugins.json'),
        (Join-Path $home1 '.copilot\config.json'), (Join-Path $home1 '.copilot\settings.json'))
    $present = @($configs | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    $backup = Join-Path $Target ('backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    if ($present.Count -gt 0) { Step "back up $($present.Count) config file(s) to $backup : $($present -join ', ')" } else { Say 'No Claude Code or Copilot config file exists yet, so there is nothing to back up.' }
    if (-not $dry -and $present.Count -gt 0) {
        New-Item -ItemType Directory -Force -Path $backup | Out-Null
        foreach ($file in $present) {
            $rel = $file.Substring($home1.Length).TrimStart('\').Replace('\', '_')
            Copy-Item -LiteralPath $file -Destination (Join-Path $backup $rel) -Force
        }
    }
    foreach ($tool in @(@{ Name = 'claude'; Cmds = $claudeCmds }, @{ Name = 'copilot'; Cmds = $copilotCmds })) {
        if (-not (Get-Command $tool.Name -ErrorAction SilentlyContinue)) {
            Say "$($tool.Name) was not found on PATH: run its commands above when it is installed."
            continue
        }
        foreach ($c in $tool.Cmds) {
            Step "run: $c"
            if (-not $dry) {
                # An already registered marketplace or installed plugin answers with an error: it is reported, not fatal.
                $text = & cmd /c "$c 2>&1"
                Say ($text -join "`n")
                if ($LASTEXITCODE -ne 0) { $problems.Add("'$c' ended with exit $LASTEXITCODE (already done, or see its message).") }
            }
        }
    }
}
else { Say 'Nothing was registered (add -RegisterPlugin to run these commands after a backup of the config files).' }

Say ''
if ($problems.Count -gt 0) { Say 'To fix:'; foreach ($p in $problems) { Say "  - $p" } }
if (-not $dry) {
    $exe = Join-Path $Target 'oml.exe'
    Say "Check: $(Quote $exe) version"
    Say 'Service Studio 11 is needed only for the commands that open a module (inspect, describe, apply, ...). doc, memory, find on a map and the plugin work without it.'
}
exit 0
