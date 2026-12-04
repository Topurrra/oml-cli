# oml watch: what changed in the environment since the last run, against the mock of oml's part inside Service Studio
# (tests/studio-addin-mock.ps1), never a real Service Studio. Checks the baseline run (downloads, compares nothing), a run after a
# module changed (reviewed against the copy it replaced: previous/, a review file, the report in .oml/watch), a new module
# (checked), a run with nothing new, the report files (report.json, report.md, latest.json, state.json), the change feed in the
# report, --app, bad input, no oml studio running, and commands.studio off. It needs Service Studio's libraries (review, check and
# inspect load the modules), like the other checks of modules.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'watch'
$names = @('OML_ASK', 'OML_STUDIO_HOME', 'OML_SERVICE_STUDIO', 'OML_STUDIO_URL', 'OML_SERVER_USER_VARIABLES', 'OML_TEST_LOAD_REFUSED', 'OML_TEST')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$job = $null
$proxyJob = $null
$cwd = Get-Location
$problems = Join-Path $Tmp 'mock-problems.txt'
$stderr = Join-Path $Tmp 'stderr.txt'
function Assert($Condition, $Message) { if (!$Condition) { throw "watch: $Message" } }
function Watch([string[]]$Arguments, [int]$Exit = 0) {
    $output = & $Oml watch @Arguments 2> $stderr
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if (Test-Path -LiteralPath $problems) { throw "watch: the mock saw a wrong request: $(Get-Content -LiteralPath $problems -Raw)" }
    Assert ($code -eq $Exit) "expected exit $Exit, got $code for watch $($Arguments -join ' '): $text"
    return ($text | ConvertFrom-Json)
}
function Set-StudioHome([string]$Folder, [string]$Token, [int]$Port) {
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if ($Token) { Set-Content -LiteralPath (Join-Path $Folder 'token') -Value $Token -NoNewline }
    if ($Port) { Set-Content -LiteralPath (Join-Path $Folder 'config.json') -Value "{`"port`": $Port}" }
    $env:OML_STUDIO_HOME = $Folder
}
# A proxy in front of the mock that logs each tool call as "<tool> <refresh>" (True when refresh: true was passed), to count
# what a run fetches from the server again instead of reading what oml studio keeps.
$proxyScript = {
    param([int]$Port, [int]$Target, [string]$Log, [string]$ReadyFile)
    $ErrorActionPreference = 'Stop'
    $listener = [System.Net.HttpListener]::new(); $listener.Prefixes.Add("http://127.0.0.1:$Port/"); $listener.Start()
    $http = [System.Net.Http.HttpClient]::new()
    Set-Content -LiteralPath $ReadyFile -Value 'ready'
    try {
        while ($listener.IsListening) {
            $pending = $listener.GetContextAsync()
            while (!$pending.IsCompleted) { Start-Sleep -Milliseconds 10 }
            $context = $pending.GetAwaiter().GetResult(); $request = $context.Request; $response = $context.Response
            try {
                $reader = [IO.StreamReader]::new($request.InputStream); $body = $reader.ReadToEnd(); $reader.Dispose()
                try { $msg = $body | ConvertFrom-Json -AsHashtable; if ($msg.method -eq 'tools/call') { Add-Content -LiteralPath $Log -Value "$($msg.params.name) $([bool]$msg.params.arguments.refresh)" } } catch { }
                $forward = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "http://127.0.0.1:$Target$($request.Url.AbsolutePath)")
                $forward.Content = [System.Net.Http.StringContent]::new($body, [Text.Encoding]::UTF8, 'application/json')
                foreach ($h in 'Authorization', 'Accept', 'Mcp-Session-Id') { if ($request.Headers[$h]) { [void]$forward.Headers.TryAddWithoutValidation($h, $request.Headers[$h]) } }
                $answer = $http.Send($forward)
                $bytes = $answer.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                $response.StatusCode = [int]$answer.StatusCode
                if ($answer.Content.Headers.ContentType) { $response.ContentType = $answer.Content.Headers.ContentType.ToString() }
                if ($bytes.Length -gt 0) { $response.OutputStream.Write($bytes, 0, $bytes.Length) }
            } catch { $response.StatusCode = 502 }
            $response.Close()
        }
    } finally { $listener.Stop() }
}
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    $env:OML_SERVER_USER_VARIABLES = '0'
    Set-Location $Tmp
    foreach ($f in 'r0.oml', 's0.oml', 'w0.oml', 'references-producer.oml') { Require-TestFile (Join-Path $Fixtures $f) }
    $state = Join-Path $Tmp 'mock-state.json'
    $downloads = Join-Path $Tmp 'downloads.txt'
    $readyFile = Join-Path $Tmp 'mock-ready'
    $token = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    function Set-State($Modules) { Set-Content -LiteralPath $state -Value (@{ modules = @($Modules) } | ConvertTo-Json -Depth 5) }
    function Downloads { if (Test-Path -LiteralPath $downloads) { @(Get-Content -LiteralPath $downloads) } else { @() } }
    $reg = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 3; Published = 3; Fixture = 'r0.oml' }
    $svc = [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop'; Version = 2; Published = 2; Fixture = 's0.oml' }
    Set-State @($reg, $svc)
    $project = Join-Path $Tmp 'project'
    New-Item -ItemType Directory -Force $project | Out-Null

    # 1. No oml studio: refused with what to do; bad input before any call.
    Set-StudioHome (Join-Path $Tmp 'empty-home') $null 0
    $r = Watch @('--dir', $project) 2
    Assert ($r.error -match 'not running in Service Studio: no token' -and $r.next -eq 'oml studio start') "no token: $($r | ConvertTo-Json -Compress)"
    $r = Watch @('--since', 'last week', '--dir', $project) 2
    Assert ($r.error -match '--since takes a date') "bad date: $($r.error)"
    $r = Watch @('--now') 2
    Assert ($r.error -match 'Unknown option --now') "unknown option: $($r.error)"
    $r = Watch @('--dir', (Join-Path $Tmp 'nowhere')) 2
    Assert ($r.error -match 'is not a folder') "missing folder: $($r.error)"
    Write-Host 'ok   watch: no oml studio, bad input'

    # The mock (three ports, as studio-addin-check starts it); the current one answers.
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $started = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, $downloads, $omlVersion
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    Set-StudioHome (Join-Path $Tmp 'studio-home') $token $port
    $watchHome = Join-Path $project '.oml/watch/mock-env.example.com'

    # 2. The first run is the baseline: every module downloaded, nothing compared, files written.
    $r = Watch @('--dir', $project)
    Assert ($r.run.baseline -eq $true -and $r.summary.downloaded -eq 2 -and $r.baseline -match 'baseline' -and $null -eq $r.changed -and $r.run.environment -eq 'mock-env.example.com') "baseline: $($r | ConvertTo-Json -Depth 6 -Compress)"
    foreach ($f in 'modules/Orders/Reg.oml', 'modules/Shop/RegSvc.oml', 'state.json') { Assert (Test-Path -LiteralPath (Join-Path $watchHome $f)) "baseline: $f missing in $watchHome" }
    Assert ((Test-Path -LiteralPath (Join-Path $project '.oml/watch/latest.json')) -and (Test-Path -LiteralPath $r.files.report) -and (Test-Path -LiteralPath $r.files.markdown)) 'baseline: report files'
    Assert ($r.feed.total -eq 2 -and $r.feed.changes[0].by -eq 'dev@example.com') "baseline: the change feed: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    $first = @(Downloads).Count
    Write-Host 'ok   watch: the first run is the baseline (downloads, no comparison, report files, change feed)'

    # 3. Nothing changed: nothing downloaded, nothing reported.
    $r = Watch @('--dir', $project)
    # next says nothing was downloaded, and why the feed's publishes (made before the last run downloaded them) were not.
    Assert ($r.run.previousRun -and $null -eq $r.run.baseline -and $r.summary.downloaded -eq 0 -and $null -eq $r.changed -and $r.next -match '^No module changed since the last run, so nothing was downloaded' -and $r.next -match 'lists 2 publishes \(see feed\)' -and $r.next -notmatch '--since') "no change: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert (@(Downloads).Count -eq $first) 'no change: nothing downloaded'
    # --since moves only where the change feed starts: nothing is downloaded, and next says so next to the feed's entries (it said
    # 'Nothing changed since the last run.' while the feed listed publishes since that date).
    $r = Watch @('--dir', $project, '--since', (Get-Date).AddDays(-2).ToString('yyyy-MM-dd'))
    Assert ($r.summary.downloaded -eq 0 -and $r.summary.feedEntries -eq 2 -and $r.next -match '^No module changed since the last run' -and $r.next -match '\(--since\) lists 2 publishes' -and $r.next -match '--since moves only where the feed starts') "--since with nothing new: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert (@(Downloads).Count -eq $first) '--since: nothing downloaded'
    $r = Watch @('--since') 2
    Assert ($r.error -match '--since needs a value' -and $r.error -match '--since moves only where the change feed starts') "watch usage words --since: $($r.error)"
    Write-Host 'ok   watch: a run with nothing new downloads nothing; --since moves only the change feed, and next says so'

    # 3a. A run fetches the module list from the server once: refresh on its first listing only. Pull's own listing, its
    #     application rows and the change feed read what oml studio keeps (these used to pass refresh too: 6-9 s for a run with
    #     nothing new). Through the call-logging proxy; the answer is the same as step 3's.
    $callLog = Join-Path $Tmp 'calls.txt'
    $proxyReady = Join-Path $Tmp 'proxy-ready'
    $mockPort = $port
    $proxyStarted = Start-OnFreePorts 'call-logging proxy' -Start { param($p)
        Remove-Item -LiteralPath $proxyReady -ErrorAction SilentlyContinue
        Start-Job -ScriptBlock $proxyScript -ArgumentList $p, $mockPort, $callLog, $proxyReady
    } -Ready { Test-Path -LiteralPath $proxyReady }
    $proxyJob = $proxyStarted.Handle
    Set-StudioHome (Join-Path $Tmp 'studio-home-proxy') $token $proxyStarted.Port
    $r = Watch @('--dir', $project)
    $calls = @(if (Test-Path -LiteralPath $callLog) { Get-Content -LiteralPath $callLog })
    $listings = @($calls | Where-Object { $_ -match '^(listModules|listApplications|listChanges) ' })
    $refreshed = @($listings | Where-Object { $_ -match ' True$' })
    Assert ($r.summary.downloaded -eq 0 -and $null -eq $r.changed -and $r.next -match '^No module changed since the last run') "no change through the proxy: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert ($refreshed.Count -eq 1 -and $listings[0] -eq 'listModules True' -and @($listings | Where-Object { $_ -match '^listApplications ' }).Count -ge 1 -and @($listings | Where-Object { $_ -match '^listChanges ' }).Count -eq 1) "one refreshed listing per run, the first: $($calls -join ', ')"
    Set-StudioHome (Join-Path $Tmp 'studio-home') $token $mockPort
    Stop-Job $proxyJob -ErrorAction SilentlyContinue; Remove-Job $proxyJob -Force -ErrorAction SilentlyContinue; $proxyJob = $null
    Write-Host 'ok   watch: a run fetches the module list from the server once (pull, application rows and the feed read what oml studio keeps)'

    # 4. Reg has a new version and a module is new: Reg is reviewed against the copy it replaced, RegWeb is checked.
    $reg2 = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 4; Published = 4; Fixture = 'r0.oml' }
    $web = [ordered]@{ Name = 'RegWeb'; Key = 'k-regweb'; App = 'Web'; Version = 1; Published = 1; Fixture = 'w0.oml' }
    Set-State @($reg2, $svc, $web)
    $r = Watch @('--dir', $project)
    $changed = @($r.changed)
    Assert ($changed.Count -eq 2 -and $r.summary.changed -eq 1 -and $r.summary.new -eq 1 -and $r.summary.downloaded -eq 2) "changed: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $regRow = $changed | Where-Object module -eq 'Reg'; $webRow = $changed | Where-Object module -eq 'RegWeb'
    Assert ($regRow.change -eq 'changed' -and $regRow.version -eq 4 -and $regRow.by -eq 'dev@example.com' -and (Test-Path -LiteralPath $regRow.review) -and -not $regRow.error) "Reg reviewed: $($regRow | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($webRow.change -eq 'new' -and (Test-Path -LiteralPath $webRow.check) -and -not $webRow.error) "RegWeb checked: $($webRow | ConvertTo-Json -Depth 5 -Compress)"
    Assert (Test-Path -LiteralPath (Join-Path $watchHome 'previous/Orders/Reg.oml')) 'the copy Reg replaced is in previous/'
    # The review file names the copy where it is after the run: previous/, not previous.next/ (the review ran there, and it is
    # moved once state.json is written; re-running oml review from the file used to give "file not found").
    $regReview = Get-Content -LiteralPath $regRow.review -Raw | ConvertFrom-Json
    # oml review prints neither path: watch adds both to the file it saves (it used to have neither, so nothing could be re-run).
    Assert ($regReview.before -and $regReview.after -and (Test-Path -LiteralPath $regReview.after) -and $null -ne $regReview.summary) "the review file names both copies: $(Get-Content -LiteralPath $regRow.review -Raw)"
    Assert ((Test-Path -LiteralPath $regReview.before) -and $regReview.before -notmatch 'previous\.next') "the review file's before path after the run: $($regReview.before)"
    Assert (@($regRow.usedBy).Count -ge 1) "usedBy comes from the consumers call: $($regRow | ConvertTo-Json -Compress)"
    Assert ($r.feed.total -eq 3) "the change feed in the report: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    $md = Get-Content -LiteralPath $r.files.markdown -Raw
    Assert ($md -match '## What changed' -and $md -match 'Reg' -and $md -match '## Change feed') 'report.md lists what changed and the feed'
    # Every module references System Objects, which oml inspect names "(System)": never a broken reference (each module was one).
    # The fixtures must really reference it, or the assert below proves nothing.
    foreach ($f in 'r0.oml', 'w0.oml') {
        $refs = (& $Oml inspect (Join-Path $Fixtures $f) --only references) -join "`n" | ConvertFrom-Json
        Assert (@($refs.references | Where-Object { $_.module -eq '(System)' }).Count -eq 1) "the fixture $f references (System): $($refs | ConvertTo-Json -Depth 3 -Compress)"
    }
    Assert ($r.summary.brokenReferences -eq 0 -and $null -eq $r.brokenReferences -and $md -notmatch 'references \(System\)') "System Objects is no broken reference: $($r.brokenReferences | ConvertTo-Json -Depth 4 -Compress)"
    # report.md holds every part of report.json: the review and check files, the pull block, the feed's operations.
    Assert ($md -match [regex]::Escape($regRow.review) -and $md -match [regex]::Escape($webRow.check) -and $md -match '## Download' -and $md -match [regex]::Escape($r.pull.folder) -and $md -match 'Developer operations') "report.md has every part of report.json: $md"
    Write-Host 'ok   watch: a changed module is reviewed against the copy it replaced, a new one is checked; usedBy, feed, report.md; (System) is no broken reference'

    # 4b. A new module that references a module the environment does not have: a broken reference, marked new, and report.md
    #     says the module itself is new (it used to say "new since the copy it replaced", for a module that had no copy).
    $refSpec = Join-Path $Tmp 'regref.json'
    Set-Content -LiteralPath $refSpec -Value (@{ references = @(@{ producer = ((Join-Path $Fixtures 'references-producer.oml') -replace '\\', '/'); elements = @('Customer') }) } | ConvertTo-Json -Depth 5)
    & $Oml new (Join-Path $Tmp 'regref0.oml') --name RegRef --kind CrossDevice | Out-Null
    & $Oml apply (Join-Path $Tmp 'regref0.oml') $refSpec (Join-Path $Tmp 'regref.oml') | Out-Null
    Assert (Test-Path -LiteralPath (Join-Path $Tmp 'regref.oml')) 'the module that references ReferenceProducer was not made'
    $regRef = [ordered]@{ Name = 'RegRef'; Key = 'k-regref'; App = 'Web'; Version = 1; Published = 1; Fixture = [IO.Path]::GetRelativePath($Fixtures, (Join-Path $Tmp 'regref.oml')) }
    Set-State @($reg2, $svc, $web, $regRef)
    $r = Watch @('--dir', $project)
    $broken = @($r.brokenReferences)
    Assert ($r.summary.new -eq 1 -and $r.summary.brokenReferences -eq 1 -and $broken.Count -eq 1 -and $broken[0].module -eq 'RegRef' -and $broken[0].missingProducer -eq 'ReferenceProducer' -and $broken[0].new -eq $true) "a new module's broken reference: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $md = Get-Content -LiteralPath $r.files.markdown -Raw
    Assert ($md -match 'RegRef \(Web\) references ReferenceProducer \(the module itself is new since the last run\)' -and $md -notmatch 'new since the copy it replaced') "report.md words a new module's broken reference: $md"
    Write-Host 'ok   watch: a new module''s broken reference is marked new and report.md says the module is new'

    # 5. --app limits the download to those applications; a module outside it is left alone.
    $reg3 = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 5; Published = 5; Fixture = 'r0.oml' }
    $svc3 = [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop'; Version = 3; Published = 3; Fixture = 's0.oml' }
    Set-State @($reg3, $svc3, $web)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.summary.downloaded -eq 1 -and @($r.changed).Count -eq 1 -and $r.changed[0].module -eq 'RegSvc' -and $r.feed.total -eq 1) "--app Shop: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $kept = Join-Path $watchHome 'previous/Shop/RegSvc.oml'
    Assert (Test-Path -LiteralPath $kept) "the copy RegSvc replaced is in previous/: $kept"
    $r = Watch @('--dir', $project, '--app', 'Nope') 2
    Assert ($r.error -match "No application 'Nope'" -and $r.next -eq 'oml studio apps') "an unknown application: $($r | ConvertTo-Json -Compress)"
    # A run that fails keeps previous/: the copies the last report tells you to review against (it used to delete them first).
    Assert (Test-Path -LiteralPath $kept) "a failed run (an unknown --app) deleted previous/: $kept"
    Write-Host 'ok   watch: --app limits what is downloaded and reviewed; a failed run keeps previous/'

    # A run that replaces nothing and then fails writing its report keeps previous/ too: it is emptied only after state.json
    # is written (it used to be emptied right after the download). latest.json is a folder here, so writing it fails.
    $latest = Join-Path $project '.oml/watch/latest.json'
    Remove-Item -LiteralPath $latest -Force
    New-Item -ItemType Directory -Force $latest | Out-Null
    $r = Watch @('--dir', $project, '--app', 'Shop') 2
    Assert ($r.error -match 'Could not write' -and $r.error -match 'latest\.json') "a report that cannot be written: $($r | ConvertTo-Json -Compress)"
    Assert (Test-Path -LiteralPath $kept) "a run that replaced nothing and failed writing its report deleted previous/: $kept"
    Remove-Item -LiteralPath $latest -Recurse -Force
    Remove-Item -LiteralPath "$latest.tmp" -Force -ErrorAction SilentlyContinue
    Write-Host 'ok   watch: a run that replaces nothing keeps previous/ until it has written state.json'

    # A run that replaces a module and then fails (latest.json is a folder) keeps previous/ whole: the copy it replaced went to
    # previous.next/ (it used to empty previous/ at the first replaced file). The next run resumes against previous.next/ and
    # only then replaces previous/ with it.
    $svc4 = [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop'; Version = 4; Published = 4; Fixture = 's0.oml' }
    Set-State @($reg3, $svc4, $web)
    $sentinel = Join-Path $watchHome 'previous/sentinel.txt'
    Set-Content -LiteralPath $sentinel -Value 'the last run''s copies'
    New-Item -ItemType Directory -Force $latest | Out-Null
    $r = Watch @('--dir', $project, '--app', 'Shop') 2
    Assert ($r.error -match 'Could not write' -and $r.error -match 'latest\.json') "a run that replaced a module and failed: $($r | ConvertTo-Json -Compress)"
    Assert ((Test-Path -LiteralPath $sentinel) -and (Test-Path -LiteralPath $kept)) "a run that replaced a module and failed touched previous/"
    Assert (Test-Path -LiteralPath (Join-Path $watchHome 'previous.next/Shop/RegSvc.oml')) 'the copy the failed run replaced is in previous.next/'
    Remove-Item -LiteralPath $latest -Recurse -Force
    Remove-Item -LiteralPath "$latest.tmp" -Force -ErrorAction SilentlyContinue
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.summary.resumedFromLastRun -eq 1 -and @($r.changed).Count -eq 1 -and $r.changed[0].module -eq 'RegSvc' -and $r.changed[0].change -eq 'changed' -and -not $r.changed[0].error) "the run after resumes against previous.next/: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert (-not (Test-Path -LiteralPath $sentinel) -and (Test-Path -LiteralPath $kept) -and -not (Test-Path -LiteralPath (Join-Path $watchHome 'previous.next')) -and $r.files.previous -match '[\\/]previous$') "previous/ is replaced after state.json: $($r.files | ConvertTo-Json -Compress)"
    # The resumed review was made against previous.next/: its file names previous/ now, where the copy is.
    $lastReview = (Get-Content -LiteralPath $r.changed[0].review -Raw | ConvertFrom-Json).before
    Assert ((Test-Path -LiteralPath $lastReview) -and $lastReview -notmatch 'previous\.next') "the resumed review file's before path after the run: $lastReview"
    Write-Host 'ok   watch: a run that replaces a module and fails keeps previous/; the next run resumes and replaces it'

    # 5-1. The last run could not move previous.next/ to previous/ (a file held): the next run finishes that move first (it used
    #      to delete previous.next/, the copies the last report names, before succeeding). It knows from state.json ("previous"
    #      names previous.next/) or, for an older oml's state.json without "previous", from previous/ being missing. Each run here
    #      fails writing latest.json (a folder), so what its start did stays to see.
    function Same([string]$A, [string]$B) { $A -and $B -and ([IO.Path]::GetFullPath($A).TrimEnd('\', '/') -ieq [IO.Path]::GetFullPath($B).TrimEnd('\', '/')) }
    $statePath = Join-Path $watchHome 'state.json'
    $stagingDir = Join-Path $watchHome 'previous.next'
    $previousDir = Join-Path $watchHome 'previous'
    Assert (Same (Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).previous $previousDir) "state.json names previous/: $(Get-Content -LiteralPath $statePath -Raw)"
    Move-Item -LiteralPath $previousDir -Destination $stagingDir
    New-Item -ItemType Directory -Force $previousDir | Out-Null
    $stale = Join-Path $previousDir 'half-deleted.txt'
    Set-Content -LiteralPath $stale -Value 'what a failed delete left'
    $s = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    $s.previous = $stagingDir
    Set-Content -LiteralPath $statePath -Value ($s | ConvertTo-Json -Depth 5)
    Remove-Item -LiteralPath $latest -Force   # the resumed run wrote latest.json: a file, to replace by a folder
    New-Item -ItemType Directory -Force $latest | Out-Null
    $f = Watch @('--dir', $project, '--app', 'Shop') 2
    Assert ($f.error -match 'latest\.json') "the run after a move that failed: $($f | ConvertTo-Json -Compress)"
    Assert ((Test-Path -LiteralPath $kept) -and (Test-Path -LiteralPath $lastReview) -and -not (Test-Path -LiteralPath $stale) -and -not (Test-Path -LiteralPath $stagingDir) -and
        (Same (Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).previous $previousDir)) "state.json named previous.next/: the move is finished, state.json names previous/: $(Get-Content -LiteralPath $statePath -Raw)"
    Move-Item -LiteralPath $previousDir -Destination $stagingDir
    $s = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    $s.PSObject.Properties.Remove('previous')
    Set-Content -LiteralPath $statePath -Value ($s | ConvertTo-Json -Depth 5)
    $f = Watch @('--dir', $project, '--app', 'Shop') 2
    Assert ($f.error -match 'latest\.json' -and (Test-Path -LiteralPath $kept) -and (Test-Path -LiteralPath $lastReview) -and -not (Test-Path -LiteralPath $stagingDir)) "an older state.json and previous/ missing: the move is finished: $($f | ConvertTo-Json -Compress)"
    Remove-Item -LiteralPath $latest -Recurse -Force
    Remove-Item -LiteralPath "$latest.tmp" -Force -ErrorAction SilentlyContinue
    Write-Host 'ok   watch: copies a run could not move to previous/ are moved by the next run, not deleted'

    # 5-2. A run that dies inside the download, after a file was replaced (oml-applications.json is a folder, so writing it
    #      fails after RegSvc's new version is in place and in the manifest): pending.json was written before the replacement,
    #      so the next run reviews RegSvc against the copy in previous.next/ (pending.json used to be written only after the
    #      download: the next run found none, deleted previous.next/ and took the new version as seen, never reviewed).
    $svc5 = [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop'; Version = 5; Published = 5; Fixture = 's0.oml' }
    $pendingFile = Join-Path $watchHome 'pending.json'
    Set-State @($reg3, $svc5, $web)
    $appsFile = Join-Path $watchHome 'modules/oml-applications.json'
    Remove-Item -LiteralPath $appsFile -Force
    New-Item -ItemType Directory -Force $appsFile | Out-Null
    $f = Watch @('--dir', $project, '--app', 'Shop') 2
    Assert ($f.error -match 'oml-applications\.json') "a run that dies after replacing a file: $($f | ConvertTo-Json -Compress)"
    $left = @(Get-Content -LiteralPath $pendingFile -Raw | ConvertFrom-Json)
    Assert ($left.Count -eq 1 -and $left[0].module -eq 'RegSvc' -and $left[0].version -eq 5 -and $left[0].before -match 'previous\.next' -and (Test-Path -LiteralPath $left[0].before)) "pending.json names the replaced module and its copy: $(Get-Content -LiteralPath $pendingFile -Raw)"
    Remove-Item -LiteralPath $appsFile -Recurse -Force
    Remove-Item -LiteralPath "$appsFile.tmp" -Force -ErrorAction SilentlyContinue
    # 5-3. The same run resumed while a file in previous/ is held, so previous/ cannot be replaced: the copies stay in
    #      previous.next/, and the saved report (latest.json, report.json, report.md: what the dashboard reads) says so in its
    #      warnings and files.previous, with next (they used to be written before that step, without them).
    $held = Join-Path $previousDir 'held.txt'
    Set-Content -LiteralPath $held -Value 'held open'
    $handle = [IO.File]::Open($held, 'Open', 'Read', 'None')
    try { $r = Watch @('--dir', $project, '--app', 'Shop') } finally { $handle.Dispose() }
    $svcRow = @($r.changed | Where-Object module -eq 'RegSvc')[0]
    Assert ($r.summary.resumedFromLastRun -eq 1 -and $svcRow.change -eq 'changed' -and $null -eq $svcRow.copyBefore -and -not $svcRow.error) "the run after the one that died reviews RegSvc: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert ((Same $r.files.previous $stagingDir) -and @($r.warnings | Where-Object { $_ -match 'could not be replaced' }).Count -eq 1) "previous/ held: the copies stay in previous.next/: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $saved = Get-Content -LiteralPath (Join-Path $project '.oml/watch/latest.json') -Raw | ConvertFrom-Json
    $savedRun = Get-Content -LiteralPath $r.files.report -Raw | ConvertFrom-Json
    $savedMd = Get-Content -LiteralPath (Join-Path $project '.oml/watch/latest.md') -Raw
    foreach ($s in $saved, $savedRun) {
        Assert ((Same $s.files.previous $stagingDir) -and @($s.warnings | Where-Object { $_ -match 'could not be replaced' }).Count -eq 1 -and $s.next -eq $r.next) "the saved report has the late warning, files and next: $($s | ConvertTo-Json -Depth 6 -Compress)"
    }
    Assert ($savedMd -match 'could not be replaced' -and $savedMd -match '## Files' -and $savedMd -match [regex]::Escape($stagingDir) -and $savedMd -match '## Next') "latest.md has the late warning, files and next: $savedMd"
    # The next run finishes the move (state.json names previous.next/), says so, and then empties previous/ (it replaced nothing).
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert (@($r.warnings | Where-Object { $_ -match 'this run moved them there' }).Count -eq 1 -and -not (Test-Path -LiteralPath $stagingDir) -and (Same $r.files.previous $previousDir)) "the move is finished by the next run: $($r | ConvertTo-Json -Depth 4 -Compress)"
    # 5-4. state.json names previous/, but previous/ is missing and previous.next/ holds the copies (a move that failed after
    #      previous/ was deleted, and state.json could not be rewritten): the next run moves them, never deletes them (it
    #      trusted state.json and deleted previous.next/).
    Assert (Same (Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).previous $previousDir) "state.json names previous/: $(Get-Content -LiteralPath $statePath -Raw)"
    Move-Item -LiteralPath $previousDir -Destination $stagingDir
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert (@($r.warnings | Where-Object { $_ -match 'this run moved them there' }).Count -eq 1 -and -not (Test-Path -LiteralPath $stagingDir) -and (Test-Path -LiteralPath $previousDir)) "state.json names previous/, previous/ missing: the copies are moved: $($r | ConvertTo-Json -Depth 4 -Compress)"
    # 5-5. pending.json whose copy is under previous.next/ while previous.next/ was already moved to previous/ (a run that
    #      stopped between that move and deleting pending.json): the copy is found under previous/ (it was "copy missing"), and
    #      it is kept for the next report. And a pending.json of an older oml whose copy is in previous/: kept too (previous/
    #      was replaced at the end of the run and the copy lost).
    $svcCopy = Join-Path $previousDir 'Shop/RegSvc.oml'
    foreach ($beforePath in (Join-Path $stagingDir 'Shop/RegSvc.oml'), $svcCopy) {
        New-Item -ItemType Directory -Force (Split-Path $svcCopy) | Out-Null
        Copy-Item -LiteralPath (Join-Path $watchHome 'modules/Shop/RegSvc.oml') $svcCopy -Force
        Set-Content -LiteralPath $pendingFile -Value (@(@{ module = 'RegSvc'; application = 'Shop'; version = 5; file = 'Shop/RegSvc.oml'; before = $beforePath }) | ConvertTo-Json -AsArray)
        $r = Watch @('--dir', $project, '--app', 'Shop')
        $svcRow = @($r.changed | Where-Object module -eq 'RegSvc')[0]
        Assert ($r.summary.resumedFromLastRun -eq 1 -and $svcRow.change -eq 'changed' -and $null -eq $svcRow.copyBefore) "a pending copy under previous/ ($beforePath): $($svcRow | ConvertTo-Json -Compress)"
        Assert ((Test-Path -LiteralPath $svcCopy) -and -not (Test-Path -LiteralPath $stagingDir)) "the pending copy is kept in previous/ ($beforePath)"
        $reviewBefore = (Get-Content -LiteralPath $svcRow.review -Raw | ConvertFrom-Json).before
        Assert ((Test-Path -LiteralPath $reviewBefore) -and $reviewBefore -notmatch 'previous\.next') "the review names the kept copy: $reviewBefore"
    }
    Write-Host 'ok   watch: pending.json is written before a file is replaced; the saved report has late warnings, files and next; copies under previous/ are found and kept'

    # 5a. A module left pending by a run that stopped, outside this run's --app, is reviewed again but was never counted by this
    #     pull: summary.unchanged must not subtract it (RegSvc is the one unchanged module of Shop).
    $pendingFile = Join-Path $watchHome 'pending.json'
    Set-Content -LiteralPath $pendingFile -Value (@(@{ module = 'Reg'; application = 'Orders'; version = 4; file = 'Orders/Reg.oml'; before = $null }) | ConvertTo-Json -AsArray)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.summary.resumedFromLastRun -eq 1 -and $r.summary.unchanged -eq 1 -and $r.summary.downloaded -eq 0) "a pending module outside --app: $($r.summary | ConvertTo-Json -Compress)"
    Assert (-not (Test-Path -LiteralPath $pendingFile)) 'pending.json is deleted after the run'
    # Reg was pulled before but has no copy from then (before null): marked apart from a new module, and report.md says so.
    $regRow = @($r.changed | Where-Object module -eq 'Reg')[0]
    $md = Get-Content -LiteralPath $r.files.markdown -Raw
    Assert ($regRow.change -eq 'new' -and $regRow.copyBefore -eq 'missing' -and $md -match 'copy from then is missing' -and $md -notmatch 'Check \(a new module\)') "a module whose copy before is missing: $($regRow | ConvertTo-Json -Compress)"
    Write-Host 'ok   watch: a resumed module outside --app is not subtracted from unchanged'

    # 5c. pending.json keeps "new" for a module that was new in the run that stopped: resumed, it stays a new module (checked, no
    #     copyBefore; the stopped run had put it in the manifest, so it used to be "pulled before, copy missing"). A module pulled
    #     before whose copy is missing (RegRef, no flag): its broken reference is not marked new, and its note says whether it had
    #     it is not known (it used to be marked new while report.md said unknown).
    Set-Content -LiteralPath $pendingFile -Value (@(
        @{ module = 'RegWeb'; application = 'Web'; version = 1; file = 'Web/RegWeb.oml'; before = $null; new = $true },
        @{ module = 'RegRef'; application = 'Web'; version = 1; file = 'Web/RegRef.oml'; before = $null }) | ConvertTo-Json -AsArray)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    $webRow = @($r.changed | Where-Object module -eq 'RegWeb')[0]
    $refRow = @($r.changed | Where-Object module -eq 'RegRef')[0]
    Assert ($webRow.change -eq 'new' -and $null -eq $webRow.copyBefore -and $webRow.check -and (Test-Path -LiteralPath $webRow.check)) "a module new in the run that stopped: $($webRow | ConvertTo-Json -Compress)"
    $refBroken = @($r.brokenReferences | Where-Object module -eq 'RegRef')
    Assert ($refRow.copyBefore -eq 'missing' -and $refBroken.Count -eq 1 -and $null -eq $refBroken[0].new -and $refBroken[0].note -match 'copy from then is missing, so whether it had this reference too is not known') "a broken reference of a module whose copy is missing: $($refBroken | ConvertTo-Json -Compress)"
    $md = Get-Content -LiteralPath $r.files.markdown -Raw
    Assert ($md -match 'Check \(a new module\)' -and $md -match 'RegRef \(Web\) references ReferenceProducer\. The environment has no module of this name\. The module was pulled before') "report.md for both: $md"
    Write-Host 'ok   watch: a resumed new module stays new; a missing copy leaves new out of its broken references, with a note'

    # 5d. The change feed's rows carry no application (ListCommits leaves it empty, and the add-on's module list could not be
    #     read): watch places each row from the module list it fetched in step 1, by key. One --app keeps that application's
    #     rows and operations (the feed was empty); several --app keep theirs and say how many were left out; a module list cut
    #     short leaves a row of a module past it without an application, named in applicationNote, never counted as another
    #     application's.
    function Set-FeedState($Modules) { Set-Content -LiteralPath $state -Value (@{ modules = @($Modules); changesNoApp = $true } | ConvertTo-Json -Depth 5) }
    Set-FeedState @($reg3, $svc5, $web)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.feed.total -eq 1 -and $r.feed.changes[0].module -eq 'RegSvc' -and $r.feed.changes[0].application -eq 'Shop' -and $null -eq $r.feed.operations -and $null -eq $r.summary.feedPartial) "one --app, rows without an application: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    $r = Watch @('--dir', $project, '--app', 'Shop,Web')
    $feedApps = @($r.feed.changes | ForEach-Object { "$($_.module)=$($_.application)" }) -join ','
    Assert ($r.feed.total -eq 2 -and $feedApps -eq 'RegSvc=Shop,RegWeb=Web' -and $r.feed.applicationsNote -match '^Only the changes of Shop, Web \(--app\): 1 of other applications') "two --app, rows without an application: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    # The developer operation on Reg (application Orders) is left out too, and counted in the note (two --app kept every operation).
    Assert ($null -eq $r.feed.operations -and $r.feed.applicationsNote -match '1 developer operation on modules of other applications') "two --app, operations of another application: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    $ghost = [ordered]@{ Name = 'Ghost'; Key = 'k-ghost'; App = 'Shop'; Version = 1; Published = 1; Fixture = 's0.oml'; Hidden = $true }
    Set-FeedState @($reg3, $svc5, $web, $ghost)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.feed.total -eq 1 -and $r.feed.changes[0].module -eq 'RegSvc' -and $r.feed.applicationNote -match '^1 change has no application: the environment''s module list has no module Ghost' `
        -and $r.feed.applicationNote -match 'past the module list, which was cut short' -and $r.feed.applicationNote -match 'left out' -and @($r.warnings | Where-Object { $_ -match 'oml studio listed' }).Count -eq 1) "an incomplete module list: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Set-State @($reg3, $svc5, $web)
    Write-Host 'ok   watch: feed rows without an application are placed from the module list (one --app, two --app, a list cut short)'

    # 5e. How a run takes a review or check, with a fake Core (oml watch-test): a review that could not read a part or had a rule
    #     fail keeps them in the module's row, the report warnings, report.md and next (it said "Nothing new to fix."); a module
    #     the model refuses is skipped with a note; a Core that throws is that module's error, never the end of the run.
    $t = & $Oml watch-test 2>&1
    Assert ($LASTEXITCODE -eq 0 -and ($t -join "`n") -eq 'ok') "watch-test: $($t -join "`n")"
    # oml review counts unreadable parts as it lists them (a part that fails in both copies said "2 parts" over a list of 1).
    $t = & $Oml review-count-test 2>&1
    Assert ($LASTEXITCODE -eq 0 -and ($t -join "`n") -eq 'ok') "review-count-test: $($t -join "`n")"
    # A module Service Studio's model refuses outside Service Studio (one OutSystems protects, such as OutSystems Sample Data;
    # OML_TEST_LOAD_REFUSED stands in for it): oml review and oml inspect say so (exit 2, no "bug in oml"); watch skips it, new
    # and then changed, with a note in its row, warnings, report.md and latest.json, and keeps the download. The run finishes:
    # it crashed with exit 4, left pending.json and an empty report folder, and every later run crashed the same way.
    $env:OML_TEST_LOAD_REFUSED = 'Sample_'
    $refusedCopy = Join-Path $Tmp 'Sample_Refused.oml'
    Copy-Item -LiteralPath (Join-Path $Fixtures 'r0.oml') $refusedCopy -Force
    # The hook is a test's only: set by itself (no OML_TEST=1), a real load of a matching file goes on as usual.
    $o = (& $Oml inspect $refusedCopy --only references 2>&1) -join "`n"
    Assert ($LASTEXITCODE -eq 0 -and $o -notmatch 'Load is not allowed') "OML_TEST_LOAD_REFUSED without OML_TEST refuses nothing: $o"
    $env:OML_TEST = '1'
    foreach ($line in @(@('review', $refusedCopy, $refusedCopy), @('inspect', $refusedCopy, '--only', 'references'))) {
        $o = (& $Oml @line 2>&1) -join "`n"
        Assert ($LASTEXITCODE -eq 2 -and $o -match 'Load is not allowed for this module: Service Studio''s model does not open this module' -and $o -notmatch 'This is a bug in oml') "$($line[0]) of a refused module: $o"
    }
    $sample = [ordered]@{ Name = 'Sample_Customer_CS'; Key = 'k-sample'; App = 'Sample Data'; Version = 1; Published = 1; Fixture = 'r0.oml' }
    Set-State @($reg3, $svc5, $web, $sample)
    $reportsDir = Join-Path $watchHome 'reports'
    foreach ($round in 1, 2) {
        if ($round -eq 2) { $sample.Version = 2; $sample.Published = 2; Set-State @($reg3, $svc5, $web, $sample) }
        $verb = @('checked', 'reviewed')[$round - 1]
        $r = Watch @('--dir', $project, '--app', 'Sample Data')
        $row = @($r.changed | Where-Object module -eq 'Sample_Customer_CS')[0]
        Assert ($row.change -eq @('new', 'changed')[$round - 1] -and $row.notRead -match 'does not open this module outside Service Studio' -and $row.notRead -match 'Sample_Customer_CS\.oml' -and -not $row.error -and $null -eq $row.newFindings) "round ${round}: the refused module's row: $($r | ConvertTo-Json -Depth 6 -Compress)"
        Assert ($r.summary.notRead -eq 1 -and $null -eq $r.summary.analysisFailed -and @($r.warnings | Where-Object { $_ -match "^Sample_Customer_CS \(Sample Data\) was not $verb and its references were not read" }).Count -eq 1) "round ${round}: summary and warnings: $($r | ConvertTo-Json -Depth 6 -Compress)"
        Assert ($r.next -match 'Not everything was compared' -and $r.next -match 'cannot read at all' -and $r.next -notmatch 'Nothing new to fix') "round ${round}: next: $($r.next)"
        Assert (Test-Path -LiteralPath (Join-Path $watchHome 'modules/Sample Data/Sample_Customer_CS.oml')) "round ${round}: the download is kept"
        $saved = Get-Content -LiteralPath (Join-Path $project '.oml/watch/latest.json') -Raw | ConvertFrom-Json
        $md = Get-Content -LiteralPath $r.files.markdown -Raw
        Assert (@($saved.warnings | Where-Object { $_ -match 'Sample_Customer_CS' }).Count -eq 1 -and $saved.summary.notRead -eq 1 -and $md -match '- Not read: ' -and $md -match '\| not read \|') "round ${round}: latest.json and report.md: $md"
        Assert (-not (Test-Path -LiteralPath (Join-Path $watchHome 'pending.json'))) "round ${round}: pending.json is settled"
        $empty = @(Get-ChildItem -LiteralPath $reportsDir -Directory | Where-Object { -not (Get-ChildItem -LiteralPath $_.FullName -Force) })
        Assert ($empty.Count -eq 0) "round ${round}: an empty report folder: $($empty.Name -join ', ')"
    }
    $r = Watch @('--dir', $project, '--app', 'Sample Data')
    Assert ($r.summary.downloaded -eq 0 -and $null -eq $r.changed) "the run after: nothing pending: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Remove-Item -LiteralPath Env:OML_TEST_LOAD_REFUSED
    Remove-Item -LiteralPath Env:OML_TEST
    Set-State @($reg3, $svc5, $web)
    Write-Host 'ok   watch: review warnings and unreadable parts reach the report; a module the model refuses is skipped with a note, the run finishes'

    # 5b. The gate fails closed (ProjectConfig.GateFolders), in the launcher too: run from a folder whose profile has
    # commands.studio off, for a --dir project that has it on (the default), it is refused, nothing downloaded: the current
    # folder's project counts as well as the --dir one (this used to read only the --dir project and run).
    $other = Join-Path $Tmp 'other-folder'
    New-Item -ItemType Directory -Force $other | Out-Null
    & $Oml config init --dir $other | Out-Null
    & $Oml config set commands.studio off --dir $other | Out-Null
    Set-Location $other
    $before = @(Downloads).Count
    $r = Watch @('--dir', $project) 2
    Assert ($r.setting -eq 'commands.studio' -and $r.error -match [regex]::Escape($other) -and @(Downloads).Count -eq $before) "--dir project has commands.studio on, the current folder off: $($r | ConvertTo-Json -Compress)"
    Set-Location $cwd
    Write-Host 'ok   watch: the commands.studio gate fails closed: the current folder off refuses a --dir project that has it on'

    # 6. commands.studio off: refused, nothing downloaded.
    & $Oml config init --dir $project | Out-Null
    & $Oml config set commands.studio off --dir $project | Out-Null
    $before = @(Downloads).Count
    $r = Watch @('--dir', $project) 2
    Assert ($r.setting -eq 'commands.studio' -and $r.error -match 'commands.studio is off' -and @(Downloads).Count -eq $before) "commands.studio off: $($r | ConvertTo-Json -Compress)"
    Write-Host 'ok   watch: commands.studio off refuses it'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    if ($proxyJob) { Stop-Job $proxyJob -ErrorAction SilentlyContinue; Remove-Job $proxyJob -Force -ErrorAction SilentlyContinue }
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-TestWorkFolder $Tmp
}
