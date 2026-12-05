# Shared by server-check.ps1 and lifetime-check.ps1: the platform server and LifeTime commands do not exist.
# Every line below must answer like any unknown command or option (exit 2), make no network attempt (a listener on a
# free loopback port sees no connection), write no file, and no help, docs, config example or MCP list names them.
function Test-NoServer([string]$Oml, [string]$Work) {
    function Fail($m) { throw "no-server: $m" }
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $names = 'OML_SERVER_HOST', 'OML_SERVER_USER', 'OML_SERVER_PASSWORD', 'OML_LIFETIME_HOST', 'OML_LIFETIME_TOKEN', 'OML_LIFETIME_INSECURE_LOCALHOST'
    $saved = @{}; foreach ($n in $names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
    $dir = Join-Path $Work 'noserver'
    New-Item -ItemType Directory -Force $dir | Out-Null
    Push-Location $dir
    try {
        $env:OML_SERVER_HOST = "127.0.0.1:$port"; $env:OML_SERVER_USER = 'u'; $env:OML_SERVER_PASSWORD = 'not-a-real-password'
        $env:OML_LIFETIME_HOST = "127.0.0.1:$port"; $env:OML_LIFETIME_TOKEN = 'not-a-real-token'; $env:OML_LIFETIME_INSECURE_LOCALHOST = '1'
        $before = @(Get-ChildItem -Force -Recurse | ForEach-Object FullName).Count
        $lines = @(
            @('server'), @('server', 'modules'), @('server', 'pull', 'M', '--out', 'm.oml'), @('server', 'check'), @('server', '--help'),
            @('lifetime'), @('lifetime', 'environments'), @('lifetime', 'apps'), @('lifetime', 'download', 'A', '--env', 'E', '--out', 'out'), @('lifetime', 'deploy', 'A'), @('lifetime', '--help'),
            @('lt', 'apps'),
            @('review', '--server', 'M', '1', '2'), @('check', '--team', 'T'), @('architecture', '--team', 'T'), @('architecture', '--team', 'T', '--out', 'a.html')
        )
        foreach ($line in $lines) {
            $text = (& $Oml @line 2>&1 | Out-String)
            $code = $LASTEXITCODE
            $first = $line[0]
            if ($first -in 'server', 'lifetime', 'lt') {
                if ($line -contains '--help') { if ($code -ne 0 -or $text -match 'lifetime|oml server') { Fail "'$($line -join ' ')' help names it: exit $code" } }
                else {
                    if ($code -ne 2) { Fail "'$($line -join ' ')': exit $code, expected 2" }
                    if ($text -notmatch "Unknown command '$first'") { Fail "'$($line -join ' ')' is not the unknown-command answer: $text" }
                }
            }
            elseif ($first -in 'review', 'check', 'architecture') {
                if ($code -ne 2 -or $text -notmatch 'Unknown option --(server|team)') { Fail "'$($line -join ' ')': exit $code, not the unknown-option answer: $text" }
            }
            if ($text -match 'lifetime|oml server|--server|--team\b|OML_SERVER|OML_LIFETIME' -and $first -ne 'review' -and $first -ne 'check' -and $first -ne 'architecture' -and $line -notcontains '--help') {
                if ($text -notmatch "Unknown command '(server|lifetime|lt)'") { Fail "output of '$($line -join ' ')' names a hidden feature: $text" }
            }
        }
        if ($listener.Pending()) { Fail 'a command connected to the network' }
        if (@(Get-ChildItem -Force -Recurse | ForEach-Object FullName).Count -ne $before) { Fail 'a command wrote a file' }
        # Help, config example, commands table and MCP tool list never name them. Closest-name suggestions never offer them.
        $all = (& $Oml help --all 2>&1 | Out-String) + (& $Oml help 2>&1 | Out-String) + (& $Oml config example 2>&1 | Out-String) + (& $Oml commands 2>&1 | Out-String) + (& $Oml doctor 2>&1 | Out-String)
        if ($all -match '(?i)lifetime|oml server|--server(?! <url>)|OML_SERVER|OML_LIFETIME|serverHost|autoApprove\.deploy|commands\.server') { Fail "help, config example, commands or doctor names it: $($Matches[0])" }
        $sugg = (& $Oml servr 2>&1 | Out-String) + (& $Oml lifetim 2>&1 | Out-String) + (& $Oml serve 2>&1 | Out-String)
        if ($sugg -match '"(server|lifetime)"') { Fail "did-you-mean offers it: $sugg" }
        $mcp = (@('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}', '{"jsonrpc":"2.0","method":"notifications/initialized"}', '{"jsonrpc":"2.0","id":2,"method":"tools/list"}') | & $Oml mcp 2>&1 | Out-String)
        if ($mcp -notmatch '"tools"') { Fail 'oml mcp tools/list gave no tools' }
        if ($mcp -match '(?i)lifetime|oml server|review --server|--team\b') { Fail "the MCP tool list names it: $($Matches[0])" }
        # An old config file that still has the removed keys: ignored without a word.
        New-Item -ItemType Directory -Force (Join-Path $dir '.oml') | Out-Null
        Set-Content -LiteralPath (Join-Path $dir '.oml/oml-config.json') -Value '{"version":1,"autoApprove":{"deploy":true},"commands":{"lifetime":false,"server":true},"outsystems":{"serverHost":"h.example.test","lifetimeHost":"l.example.test"}}'
        $cfg = (& $Oml config 2>&1 | Out-String) -replace '[^\s"]*noserver[^\s"]*', ''
        if ($cfg -match '(?i)lifetime|serverHost|autoApprove\.deploy|commands\.server|unknown setting') { Fail "an old config key is mentioned: $($Matches[0])" }
        # The docs a user or agent reads.
        $root = Join-Path $PSScriptRoot '..'
        $hit = Get-ChildItem -Recurse -File (Join-Path $root 'skill'), (Join-Path $root 'prompts') | Select-String -Pattern 'oml lifetime|oml server|OML_SERVER_|OML_LIFETIME_|autoApprove\.deploy|commands\.server|commands\.lifetime' | Where-Object { $_.Line -notmatch 'never sent to the page' } | Select-Object -First 1   # that line is the dashboard section, edited with the dashboard
        if ($hit) { Fail "a doc names it: $($hit.Path):$($hit.LineNumber)" }
    }
    finally {
        Pop-Location
        $listener.Stop()
        foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
    }
}
