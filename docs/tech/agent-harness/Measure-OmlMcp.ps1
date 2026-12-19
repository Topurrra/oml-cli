#requires -Version 7.4
<#
  Exercise only the built-in command catalog. No module or model is required.
  Supply the exact path to the oml.exe build under test.
  The temporary local app-data folder is kept for inspection.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Oml)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Oml).ProviderPath
$folder = Join-Path ([IO.Path]::GetTempPath()) ('oml-mcp-metrics-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($folder)
$utf = [Text.UTF8Encoding]::new($false)

function Invoke-OmlCatalogProbe {
    param([string[]]$Arguments, [string[]]$Messages = @())
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = $folder
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardInputEncoding = $utf
    $info.StandardOutputEncoding = $utf
    $info.StandardErrorEncoding = $utf
    $info.Environment['LOCALAPPDATA'] = $folder
    $info.Environment['APPDATA'] = $folder
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $proc = [Diagnostics.Process]::Start($info)
    try {
        $out = $proc.StandardOutput.ReadToEndAsync()
        $err = $proc.StandardError.ReadToEndAsync()
        foreach ($msg in $Messages) { $proc.StandardInput.WriteLine($msg) }
        $proc.StandardInput.Close()
        if (-not $proc.WaitForExit(60000)) {
            $proc.Kill($true)
            throw 'The catalog probe timed out.'
        }
        if ($proc.ExitCode -ne 0) { throw "Probe failed with exit $($proc.ExitCode). $($err.Result)" }
        $out.Result.Trim()
    } finally { $proc.Dispose() }
}

function New-OmlRequestLine {
    param([int]$Id, [string]$Method, [hashtable]$Params = @{})
    $line = [ordered]@{jsonrpc = '2.0'; method = $Method; params = $Params}
    if ($Id -gt 0) { $line['id'] = $Id }
    $line | ConvertTo-Json -Depth 12 -Compress
}

$cases = [ordered]@{
    catalog = @('commands')
    checkEntry = @('commands', '--select', 'commands[?name=check]')
    checkRoute = @('commands', '--select', 'commands[?name=check].{name,mcp}')
    badSelector = @('commands', '--select', 'bogus.path')
}
$messages = @(
    New-OmlRequestLine 1 'initialize' @{
        protocolVersion = '2025-11-25'
        clientInfo = @{name='oml-catalog-probe'; version='1'}
        capabilities = @{}
    }
    New-OmlRequestLine 0 'notifications/initialized'
    New-OmlRequestLine 2 'tools/list'
    $id = 2
    foreach ($key in $cases.Keys) {
        $id++
        New-OmlRequestLine $id 'tools/call' @{name='read'; arguments=@{args=$cases[$key]}}
    }
)
$replies = @{}
$wireBytes = @{}
foreach ($line in ((Invoke-OmlCatalogProbe -Arguments @('mcp') -Messages $messages) -split '\r?\n')) {
    $message = $line | ConvertFrom-Json -AsHashtable -Depth 100
    if ($message.error) {throw $message.error.message}
    $id = [int]$message.id
    if ($replies.ContainsKey($id)) { throw "Duplicate response $id" }
    $replies[$id] = $message.result
    $wireBytes[$id] = $utf.GetByteCount($line)
}
foreach ($id in 1..6) {if (-not $replies.ContainsKey($id)) {throw "Missing reply $id"}}

$observations = @(
    $id = 2
    foreach ($key in $cases.Keys) {
        $id++
        $reply = $replies[$id]
        $body = $reply.content[0].text
        $result = $body | ConvertFrom-Json -AsHashtable
        [ordered]@{
            probe = $key
            textBytes = $utf.GetByteCount($body)
            responseBytes = $wireBytes[$id]
            exit = $result.exit
            isError = $reply.isError
            structured = $reply.Contains('structuredContent')
        }
    }
)
$log = Join-Path $folder 'oml-cli/usage.jsonl'
$rows = @()
$summary = $null
if (Test-Path -LiteralPath $log -PathType Leaf) {
    $rows = @(Get-Content -LiteralPath $log | ForEach-Object { $_ | ConvertFrom-Json } |
        Where-Object { $_.cmd -eq 'commands' } | Select-Object cmd, exit, bytes)
    $summary = (Invoke-OmlCatalogProbe -Arguments @('learn','usage','--file',$log,'--json') | ConvertFrom-Json).commands
}
[ordered]@{
    version = $replies[1].serverInfo.version
    protocol = $replies[1].protocolVersion
    toolListBytes = $wireBytes[2]
    tools = @($replies[2].tools.name)
    catalogCount = ($replies[3].content[0].text | ConvertFrom-Json).output.commands.Count
    results = $observations
    commandLog = $rows
    learnUsage = $summary
    privateScratch = $folder
} | ConvertTo-Json -Depth 10
