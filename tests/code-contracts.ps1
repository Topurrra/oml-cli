param([string]$Oml = (Join-Path $PSScriptRoot '../src/bin/Release/net10.0/oml.exe'),
      [string]$Tmp = (Join-Path $PSScriptRoot '../tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = (Resolve-Path $Oml).Path
$work = New-TestFolder $Tmp 'contracts'
function Require-Contract($Condition, $Message) {
    if (!$Condition) { throw "code contracts: $Message" }
}
Push-Location $work
try {
    Set-TestConfig $work
    Set-Content .oml/codemode.json '{"limits":{"max_calls":9}}' -Encoding utf8NoBOM
    $check = & $Oml code run --check --json 'tools.oml.write(args=["new","never.oml"])' | ConvertFrom-Json
    Require-Contract ($LASTEXITCODE -eq 0 -and $check.result.plan.limits.max_calls -eq 9 -and
        !$check.executionId -and !(Test-Path never.oml)) 'preflight must report configured limits without running'
    foreach ($bad in 'arg=["help"]', 'args=[]', 'args="help"', 'args=["show",1]', '{"args":False}') {
        $check = & $Oml code run --check --json ("x=1" + [char]10 + "tools.oml.read($bad)") | ConvertFrom-Json
        Require-Contract ($LASTEXITCODE -ne 0 -and $check.error.type -eq 'InvalidArguments' -and
            $check.error.line -eq 2 -and $check.error.tool -eq 'oml.read') "invalid command $bad"
    }
    $check = & $Oml code run --check --json 'tools.oml.read(**options)' | ConvertFrom-Json
    Require-Contract ($LASTEXITCODE -eq 0 -and $check.check) 'dynamic arguments stay with the server'
    $check = & $Oml code run --check --json 'tools.oml.read({"args":["help"]})' | ConvertFrom-Json
    Require-Contract ($LASTEXITCODE -eq 0 -and $check.check) 'positional dictionary'
    & $Oml memory init --force | Out-Null
    $note = 'Quartz "`[::1]`" C:\Orders\invoices café 🚲'
    & $Oml memory add $note --kind fact --module Orders | Out-Null
    Require-Contract ($LASTEXITCODE -eq 0) 'seed memory'
    $program = @'
read = helpers.oml.read
hit = read("memory","recall","Quartz","--module","Orders","--exact-module","--explain")["hits"][0]
return read("memory","show",hit["id"])["text"]
'@
    $r = & $Oml code run --json $program | ConvertFrom-Json
    Require-Contract ($LASTEXITCODE -eq 0 -and $r.result -ceq $note -and $r.stats.toolCalls -eq 2) 'memory JSON round trip'
    $id = $r.executionId
    $r = & $Oml code --host python run --json $program | ConvertFrom-Json
    Require-Contract ($LASTEXITCODE -eq 0 -and $r.result -ceq $note -and $r.stats.toolCalls -eq 2) 'Python memory JSON round trip'
    $first = & $Oml code get $id --slice 0:9 --json | ConvertFrom-Json
    $last = & $Oml code get $id --slice 9:4096 --json | ConvertFrom-Json
    Require-Contract ($first.hasMore -and $first.nextOffset -eq 9 -and !$last.hasMore -and
        $last.nextOffset -eq $last.total -and ($first.content + $last.content) -ceq $note) 'Unicode slices'
    Set-Content .oml/codemode.json '{"limits":{"max_result_chars":-1}}' -Encoding utf8NoBOM
    $part = & $Oml code get $id --slice 0:100 --json | ConvertFrom-Json
    Require-Contract ($LASTEXITCODE -eq 2 -and !$part.content) 'disabled previews must not leak content'
    Set-Content .oml/codemode.json '{"limits":{"max_calls":9}}' -Encoding utf8NoBOM
    foreach ($bad in '0:0','0:4097','1000:4','-1:20') {
        $part = & $Oml code get $id "--slice=$bad" --json | ConvertFrom-Json
        Require-Contract ($LASTEXITCODE -eq 2 -and !$part.content) "invalid slice $bad"
    }
    foreach ($ref in 'last',$id.Substring(0,$id.Length - 1),($id + '0')) {
        $part = & $Oml code get $ref --slice 0:10 --json | ConvertFrom-Json
        Require-Contract ($LASTEXITCODE -eq 5 -and !$part.content) 'require an exact execution ID'
    }
    $other = New-Item -ItemType Directory other
    Set-TestConfig $other.FullName
    Push-Location $other.FullName
    try {
        $part = & $Oml code get $id --slice 0:10 --json | ConvertFrom-Json
        Require-Contract ($LASTEXITCODE -eq 5 -and !$part.content) 'separate projects'
    } finally { Pop-Location }
    $snapshot = & $Oml code run --json 'return helpers.oml.read("memory","inspect","0")' | ConvertFrom-Json
    $json = & $Oml code get $snapshot.executionId --slice 0:4096 --json | ConvertFrom-Json
    Require-Contract ($json.format -eq 'json' -and ($json.content | ConvertFrom-Json).record.text -ceq $note) 'structured slice'
    & $Oml memory add 'Quartz source' --kind fact --module Orders | Out-Null
    $source = & $Oml memory show 1 | ConvertFrom-Json
    & $Oml memory link 0 supported_by 1 --revision $snapshot.result.record.revision --target-revision $source.revision | Out-Null
    Require-Contract ($LASTEXITCODE -eq 0) 'change evidence'
    $updated = & $Oml code run --json --arg-text "prior=$($snapshot.result.version)" 'return helpers.oml.read("memory","inspect","0","--version",args["prior"])' | ConvertFrom-Json
    Require-Contract ($updated.result.stale -and $updated.result.version -ne $snapshot.result.version) 'live read detects a new link'
    $old = & $Oml code get $snapshot.executionId --select result.version --json | ConvertFrom-Json
    Require-Contract ($old.value -eq $snapshot.result.version) 'retained results stay historical'
    Set-Content .oml/codemode.json '{"connectors":{"oml":{"env":{"LABEL":"Quartz"},"secrets":["LABEL"]}}}' -Encoding utf8NoBOM
    $masked = & $Oml code run --json 'return helpers.oml.read("memory","inspect","0")' | ConvertFrom-Json
    $expected = $note.Replace('Quartz','[redacted]')
    Require-Contract ($masked.result.record.text -ceq $expected) 'mask only the configured value in nested JSON'
    $part = & $Oml code get $masked.executionId --select result.record.text --slice 0:500 --json | ConvertFrom-Json
    Require-Contract ($part.content -ceq $expected) 'slice uses the saved masked value'
    $r = & $Oml code run --json 'helpers.oml.read("memory","show","999")' | ConvertFrom-Json
    Require-Contract ($r.error.type -eq 'OmlFailed' -and $r.error.tool -eq 'oml.read') 'tool failure attribution'
    $r = & $Oml code run --json @'
try:
    helpers.oml.read("memory","show","999")
except ToolError:
    pass
raise ValueError("separate")
'@ | ConvertFrom-Json
    Require-Contract ($r.error.type -eq 'ValueError' -and !$r.error.tool) 'caught failure must not taint the next error'
    Write-Host 'ok   code: preflight, memory transport and error attribution'
} finally {
    Pop-Location
    Remove-TestWorkFolder $work
}
