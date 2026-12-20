param([Parameter(Mandatory)][string]$Oml, [int[]]$Sizes = @(1000,10000),
    [ValidateRange(1,100)][int]$Runs = 3, [switch]$Features)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$exe = (Resolve-Path $Oml).Path
$root = New-Item -ItemType Directory (Join-Path $PSScriptRoot "../tmp/growth-$([guid]::NewGuid())") -Force
Set-TestConfig $root.FullName

function New-LaunchInfo([string]$Dir, [string[]]$Words) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = $Dir
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($key in 'LOCALAPPDATA','APPDATA','USERPROFILE') { $info.Environment[$key] = $root.FullName }
    $info.Environment['OML_SERVER_HOST'] = '0'
    foreach ($word in $Words) { $info.ArgumentList.Add($word) }
    return $info
}

function Start-Sample([string]$Dir, [string[]]$Words) {
    $info = New-LaunchInfo $Dir $Words
    $p = [Diagnostics.Process]::Start($info)
    [pscustomobject]@{ Process=$p; Out=$p.StandardOutput.ReadToEndAsync(); Err=$p.StandardError.ReadToEndAsync() }
}

function Measure-Connection([string]$Dir, [string[]]$Words) {
    $info = New-LaunchInfo $Dir @('mcp')
    $info.RedirectStandardInput = $true
    $p = [Diagnostics.Process]::Start($info)
    $errors = $p.StandardError.ReadToEndAsync()
    try {
        $times = foreach ($id in 0..$Runs) {
            $message = @{jsonrpc='2.0';id=$id;method='tools/call';params=@{name='read';arguments=@{args=$Words}}}
            $line = $message | ConvertTo-Json -Compress -Depth 6
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $p.StandardInput.WriteLine($line)
            $raw = $p.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(60)).GetAwaiter().GetResult()
            $watch.Stop()
            if (!$raw) { throw $errors.Result }
            $reply = $raw | ConvertFrom-Json
            $body = $reply.result.content[0].text | ConvertFrom-Json
            if ($reply.id -ne $id -or $body.exit -ne 0 -or !$body.output.hits) { throw $raw }
            if ($id -gt 0) { $watch.Elapsed.TotalMilliseconds }
        }
        [math]::Round(@($times | Sort-Object)[[int][math]::Floor($Runs/2)],2)
    } finally {
        $p.StandardInput.Close()
        if (!$p.WaitForExit(10000)) { $p.Kill() }
        $p.Dispose()
    }
}

function Complete-Sample($Job) {
    $p = $Job.Process
    $peak = 0L
    try {
        while (!$p.WaitForExit(10)) {
            $p.Refresh()
            if (!$p.HasExited) { $peak = [math]::Max($peak, $p.PeakWorkingSet64) }
        }
        if ($p.ExitCode) { throw $Job.Err.Result }
        $text = $Job.Out.Result.TrimEnd()
        [pscustomobject]@{ Result=($text | ConvertFrom-Json -AsHashtable); Peak=$peak
            Bytes=[Text.Encoding]::UTF8.GetByteCount($text); Ms=($p.ExitTime-$p.StartTime).TotalMilliseconds }
    } finally { $p.Dispose() }
}

foreach ($n in $Sizes) {
    $dir = Join-Path $root.FullName "set-$n"
    $bench = Complete-Sample (Start-Sample $root.FullName @('memory','bench',$dir,'--records',"$n",'--runs',"$Runs"))
    $query = @('memory','recall','why is the order screen slow','--module','Orders')
    $samples = @(1..$Runs | ForEach-Object { Complete-Sample (Start-Sample $dir $query) })
    $warm = Measure-Connection $dir $query
    $writes = @(1..8 | ForEach-Object { Start-Sample $dir @('memory','add',"Concurrency marker $_",'--tags','writers') })
    $ids = @($writes | ForEach-Object { (Complete-Sample $_).Result.id } | Sort-Object -Unique)
    $doctor = (Complete-Sample (Start-Sample $dir @('memory','doctor'))).Result
    if (!$doctor.ok -or $doctor.records -ne $n + 8 -or $ids.Count -ne 8) { throw 'Concurrent write mismatch' }
    $extra = $null
    if ($Features) {
        $refs = @($ids | ForEach-Object { (Complete-Sample (Start-Sample $dir @('memory','show',"$_"))).Result })
        foreach ($target in $refs[1..7]) {
            $null = Complete-Sample (Start-Sample $dir @('memory','link',$refs[0].id,'related_to',$target.id,
                '--revision',$refs[0].revision,'--target-revision',$target.revision))
            $null = Complete-Sample (Start-Sample $dir @('memory','confirm',$target.id,'--revision',$target.revision))
        }
        $extra = @{ links=(Get-Item "$dir/.oml/memory/links.v1").Length
            retention=(Get-Item "$dir/.oml/memory/retention.v1").Length
            warmWithMetadataMs=(Measure-Connection $dir $query)
            warmIntentMs=(Measure-Connection $dir ($query + @('--intent','auto','--explain'))) }
    }
    $median = ($samples | Sort-Object Ms)[[int][math]::Floor($Runs/2)]
    [pscustomobject]@{ records=$n; coldMs=[math]::Round($median.Ms,1); peakBytes=($samples.Peak | Measure-Object -Maximum).Maximum
        bytes=$median.Bytes; estimatedTokens=[math]::Ceiling($median.Bytes/4); writers=$ids.Count
        wal=$bench.Result.logBytes; index=$bench.Result.indexBytes; warmMs=$warm; metadata=$extra
        timings=$bench.Result.modes } | ConvertTo-Json -Depth 6 -Compress
}
