# Checks that the next step of a command follows the project profile (ProfileSteps): apply with a staged path asks before
# install by default, says to install now (with the command) when autoApprove.install is on and adds "profile" (the
# shorter way) to its report, leaves the install to the user when commands.install is off; apply without a staged path
# changes the module; install and apply in place name the publish when autoApprove.publish is on; and every sentence of
# the helper under each profile (oml profile-steps-test, for the steps that need a server: publish, references).
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
Require-TestFile (Join-Path $Fixtures 'r0.oml') 'fixture module r0.oml'
$Tmp = New-TestFolder $Tmp 'profile-next'
try {
function Require($condition, $message) { if (-not $condition) { throw $message } }
function Oml-Json([string[]]$Arguments) {
  $text = & $Oml @Arguments 2>&1
  $json = $null; try { $json = ($text -join "`n") | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Code = $LASTEXITCODE; Json = $json; Text = ($text -join "`n") }
}

# The helper's sentences, with the variables set inside the command.
$t = & $Oml profile-steps-test 2>&1
Require ($LASTEXITCODE -eq 0 -and ($t -join "`n") -eq 'ok') "profile-steps-test: $($t -join "`n")"
Write-Host 'ok   profile steps: each sentence under each profile'

Push-Location $Tmp
try {
  $m = Join-Path $Tmp 'Shop.oml'
  Copy-Item (Join-Path $Fixtures 'r0.oml') $m
  Set-Content (Join-Path $Tmp 'a.json') '{ "entities": [ { "name": "ProfileBasket", "attributes": [ { "name": "Label", "type": "Text" } ] } ] }' -Encoding utf8
  Set-Content (Join-Path $Tmp 'b.json') '{ "entities": [ { "name": "ProfileCoupon", "attributes": [ { "name": "Code", "type": "Text" } ] } ] }' -Encoding utf8
  Set-Content (Join-Path $Tmp 'c.json') '{ "entities": [ { "name": "ProfileVoucher", "attributes": [ { "name": "Code", "type": "Text" } ] } ] }' -Encoding utf8
  Set-TestConfig $Tmp   # this folder's own project (the run config above would otherwise be written to)
  & $Oml config set author 'Profile Check' | Out-Null   # a profile with every approval at its default
  Require (Test-Path (Join-Path $Tmp '.oml/oml-config.json')) 'oml config set made no profile'

  # 1. autoApprove.install off (default): a staged apply asks before install, and its report has no profile key.
  $r = Oml-Json @('apply', $m, 'a.json', (Join-Path $Tmp 's1.oml'))
  Require ($r.Code -eq 0 -and $r.Json.next -match 'ask before oml install\.' -and $null -eq $r.Json.profile) "install off: $($r.Text)"
  Write-Host 'ok   staged apply, autoApprove.install off: next asks before install'

  # 2. autoApprove.install on: next says to install now with the exact command; the saved report has "profile" before next.
  $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'autoApprove.install', 'on')
  $report = Join-Path $Tmp 'report2.json'
  $staged = Join-Path $Tmp 's2.oml'
  $r = Oml-Json @('apply', $m, 'a.json', $staged, '--report', $report)
  Require ($r.Code -eq 0 -and $r.Json.next -match [regex]::Escape("then install without asking: oml install $staged $m (project profile: autoApprove.install).") -and $r.Json.next -notmatch 'ask before') "install on: next $($r.Json.next)"
  Require ($r.Json.profile -match '^autoApprove\.install is on: next time run oml apply .+ a\.json without a staged path') "install on: profile $($r.Json.profile)"
  $saved = Get-Content $report -Raw
  Require ($saved.IndexOf('"profile"') -gt 0 -and $saved.IndexOf('"profile"') -lt $saved.IndexOf('"next"')) 'install on: the saved report has no profile key before next'
  Write-Host 'ok   staged apply, autoApprove.install on: next installs now, the report has profile'

  # 3. No staged path with it on: the module itself changes. autoApprove.publish on: next names the publish.
  $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'autoApprove.publish', 'on')
  $r = Oml-Json @('apply', $m, 'b.json')
  Require ($r.Code -eq 0 -and $r.Json.summary.saved -eq $true -and $r.Json.installed -eq $m -and $null -eq $r.Json.profile) "in place: $($r.Text)"
  Require ($r.Json.next -match [regex]::Escape("oml publish $m (project profile: autoApprove.publish)")) "in place, publish on: next $($r.Json.next)"
  Write-Host 'ok   apply in place: saved, next names the publish (autoApprove.publish on)'

  # 4. install's own report names the publish when autoApprove.publish is on, and has no next by default.
  $r = Oml-Json @('install', $staged, $m)
  Require ($r.Code -eq 0 -and $r.Json.next -match 'Publish without asking' -and $r.Json.next -match 'autoApprove\.publish') "install, publish on: $($r.Text)"
  & $Oml config set autoApprove.publish off | Out-Null
  $r = Oml-Json @('install', (Join-Path $Tmp 's1.oml'), $m)
  Require ($r.Code -eq 0 -and $null -eq $r.Json.next) "install, publish off: $($r.Text)"
  Write-Host 'ok   install: next names the publish only when the profile says so'

  # 5. commands.install off: a staged apply leaves the install to the user, with the command.
  & $Oml config set commands.install off | Out-Null
  $r = Oml-Json @('apply', $m, 'c.json', (Join-Path $Tmp 's5.oml'))
  Require ($r.Code -eq 0 -and $r.Json.next -match 'the user installs \(project profile: commands\.install is off\)' -and $r.Json.next -match 'only the user does: oml config set commands\.install on' -and $r.Json.next -notmatch '--no-profile' -and $null -eq $r.Json.profile) "install turned off: $($r.Text)"
  Write-Host 'ok   staged apply, commands.install off: the user installs'
}
finally { Pop-Location }
}
finally { Remove-TestFolder $Tmp }
