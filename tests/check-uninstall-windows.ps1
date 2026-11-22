# Runs the delivered script against isolated files and mocked Windows service APIs.
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$suite=Join-Path $workspace ('.local\uninstall-checks\windows-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $suite -Force|Out-Null
$suite=(Resolve-Path -LiteralPath $suite).Path
if(!$suite.StartsWith((Join-Path $workspace '.local\uninstall-checks\'),[StringComparison]::OrdinalIgnoreCase)){throw 'Unsafe fixture root'}
$sourcePath=if($env:DBMONITOR_UNINSTALL_SCRIPT){$env:DBMONITOR_UNINSTALL_SCRIPT}else{Join-Path $workspace 'release\templates\agent\Uninstall-WindowsAgent.ps1'}
$source=Get-Content $sourcePath -Raw -Encoding UTF8
$errors=$null;$tokens=$null
[System.Management.Automation.Language.Parser]::ParseInput($source,[ref]$tokens,[ref]$errors)|Out-Null
if($errors){throw ($errors|Out-String)}
$global:checks=0
function Check([string]$Name,[bool]$Value){if(!$Value){throw ('FAIL '+$Name)};$global:checks++;Write-Output ('PASS '+$Name)}
function Fixture([string]$Name){
 $global:fixture=Join-Path $suite $Name;New-Item -ItemType Directory -Path $global:fixture|Out-Null
 $global:app=Join-Path $global:fixture 'app';$global:data=Join-Path $global:fixture 'state'
 New-Item -ItemType Directory -Path $global:app,$global:data,(Join-Path $global:data 'data\logs') -Force|Out-Null
 Set-Content -LiteralPath (Join-Path $global:app 'DBMonitor.Agent.dll') 'fixture-binary'
 Set-Content -LiteralPath (Join-Path $global:data 'collector.token') 'fixture-secret-preserve'
 Set-Content -LiteralPath (Join-Path $global:data 'data\logs\event.jsonl') 'fixture-log-preserve'
 @{collectorId='acceptance-agent';dataDirectory=(Join-Path $global:data 'data');tokenFile=(Join-Path $global:data 'collector.token')}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $global:data 'agent.json') -Encoding UTF8
 $global:scriptPath=Join-Path $global:fixture 'Uninstall-WindowsAgent.ps1'
 $testSource=$source.Replace('#requires -RunAsAdministrator','').Replace('C:\Program Files\DBMonitor\Agent',$global:app).Replace('C:\ProgramData\DBMonitor\Agent',$global:data)
 [IO.File]::WriteAllText($global:scriptPath,$testSource,[Text.UTF8Encoding]::new($true))
 $global:servicePresent=$true;$global:deleteCount=0;$global:stopCount=0;$global:runningOutside=$false;$global:serviceWrong=$false;$global:deleteFails=$false
}
function Get-CimInstance {
 param($ClassName,$Filter)
 if($ClassName -eq 'Win32_Service' -and $global:servicePresent){return [PSCustomObject]@{Name='DBMonitor.Agent';StartName='EXAMPLE\monitor';PathName=('"{0}" --config "{1}"' -f (Join-Path $global:app $(if($global:serviceWrong){'Different.exe'}else{'DBMonitor.Agent.exe'})),(Join-Path $global:data 'agent.json'))}}
 if($ClassName -eq 'Win32_Process' -and $global:runningOutside){return [PSCustomObject]@{ExecutablePath=(Join-Path $global:app 'DBMonitor.Agent.exe')}}
}
function Get-Service {
 param($Name)
 $value=[PSCustomObject]@{Status='Running'}
 $value|Add-Member ScriptMethod WaitForStatus {param($s,$t)}
 $value|Add-Member ScriptMethod Dispose {}
 return $value
}
function Stop-Service {param($Name,$ErrorAction);$global:stopCount++}
function Invoke-CimMethod {
 param($InputObject,$MethodName)
 $global:deleteCount++
 if($global:deleteFails){return [PSCustomObject]@{ReturnValue=5}}
 $global:servicePresent=$false;return [PSCustomObject]@{ReturnValue=0}
}
Check 'PowerShell 5.1 syntax' ($null -eq $errors -or $errors.Count -eq 0)
Fixture 'dryrun'
& $global:scriptPath -WhatIf|Out-Null
Check 'WhatIf preserves service' ($global:stopCount -eq 0 -and $global:deleteCount -eq 0)
Check 'WhatIf preserves files and creates no receipt' ((Test-Path $global:app) -and !(Test-Path (Join-Path $global:data 'uninstall-state.json')))
& $global:scriptPath -Purge -WhatIf -WarningAction SilentlyContinue|Out-Null
Check 'Purge WhatIf needs no confirmation and changes nothing' ($global:stopCount -eq 0 -and (Test-Path $global:data))
try{& $global:scriptPath -Purge -WarningAction SilentlyContinue|Out-Null;throw 'No error'}catch{Check 'Purge requires explicit matching confirmation' ($_.Exception.Message -like '*-ConfirmPurge*')}
Check 'Missing confirmation preserves all state' ($global:stopCount -eq 0 -and (Test-Path $global:app))
Fixture 'retain'
$tokenBefore=(Get-FileHash (Join-Path $global:data 'collector.token')).Hash
$configBefore=(Get-FileHash (Join-Path $global:data 'agent.json')).Hash
& $global:scriptPath|Out-Null
Check 'Default uninstall stops and deletes only Agent service' ($global:stopCount -eq 1 -and $global:deleteCount -eq 1 -and !$global:servicePresent)
Check 'Default uninstall removes program files' (!(Test-Path $global:app))
Check 'Default preserves token and configuration bytes' ((Get-FileHash (Join-Path $global:data 'collector.token')).Hash -eq $tokenBefore -and (Get-FileHash (Join-Path $global:data 'agent.json')).Hash -eq $configBefore)
Check 'Default preserves local logs and writes receipt' ((Test-Path (Join-Path $global:data 'data\logs\event.jsonl')) -and (Test-Path (Join-Path $global:data 'uninstall-state.json')))
& $global:scriptPath|Out-Null
Check 'Repeated retained-state uninstall is safe' ($global:deleteCount -eq 1 -and (Test-Path $global:data))
& $global:scriptPath -Purge -ConfirmPurge DBMonitor.Agent -WarningAction SilentlyContinue|Out-Null
Check 'Explicit purge after default removes remaining private state' (!(Test-Path $global:data))
& $global:scriptPath -Purge -ConfirmPurge DBMonitor.Agent|Out-Null
Check 'Repeated purge does not touch service APIs' ($global:deleteCount -eq 1)
Fixture 'wrong-service';$global:serviceWrong=$true
try{& $global:scriptPath|Out-Null;throw 'No error'}catch{Check 'Wrong service executable rejected' ($_.Exception.Message -like '*paths differ*')}
Check 'Wrong service untouched' ($global:stopCount -eq 0 -and (Test-Path $global:app))
Fixture 'external-state'
$config=Get-Content (Join-Path $global:data 'agent.json') -Raw|ConvertFrom-Json;$config.tokenFile=Join-Path $global:fixture 'external.token';$config|ConvertTo-Json|Set-Content (Join-Path $global:data 'agent.json') -Encoding UTF8
try{& $global:scriptPath -Purge -ConfirmPurge DBMonitor.Agent -WarningAction SilentlyContinue|Out-Null;throw 'No error'}catch{Check 'External state path rejected' ($_.Exception.Message -like '*External/custom*')}
Fixture 'junction'
$outside=Join-Path $global:fixture 'outside';New-Item -ItemType Directory $outside|Out-Null;Set-Content (Join-Path $outside 'sentinel.txt') 'keep'
$junction=Join-Path $global:app 'escape';New-Item -ItemType Junction -Path $junction -Target $outside|Out-Null
try{& $global:scriptPath -Purge -ConfirmPurge DBMonitor.Agent -WarningAction SilentlyContinue|Out-Null;throw 'No error'}catch{Check 'Nested junction rejected before deletion' ($_.Exception.Message -like '*Reparse point*')}
Check 'Junction target and service preserved' ((Test-Path (Join-Path $outside 'sentinel.txt')) -and $global:stopCount -eq 0)
if((Get-Item -LiteralPath $junction -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){[IO.Directory]::Delete($junction)}
Fixture 'running-process';$global:runningOutside=$true
try{& $global:scriptPath|Out-Null;throw 'No error'}catch{Check 'Manual Agent process blocks file removal' ($_.Exception.Message -like '*running outside*')}
Check 'Running process case retains files' ((Test-Path $global:app) -and $global:deleteCount -eq 0)
Fixture 'delete-failure';$global:deleteFails=$true
try{& $global:scriptPath -Purge -ConfirmPurge DBMonitor.Agent -WarningAction SilentlyContinue|Out-Null;throw 'No error'}catch{Check 'Windows service deletion failure reported' ($_.Exception.Message -like '*code 5*')}
Check 'Failed service deletion preserves program and private state' ((Test-Path $global:app) -and (Test-Path $global:data))
Write-Output ($global:checks.ToString()+' Windows uninstall checks passed; service APIs mocked. No real service changed.')
