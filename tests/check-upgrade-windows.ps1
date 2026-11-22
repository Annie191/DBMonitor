# Isolated filesystem fixtures and mocked service APIs; never touches a real service.
$ErrorActionPreference='Stop'
$workspace=Split-Path -Parent $PSScriptRoot
$suite=Join-Path $workspace ('.local\upgrade-checks\'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $suite -Force|Out-Null
$source=Get-Content (Join-Path $workspace 'release\templates\agent\Upgrade-WindowsAgent.ps1') -Raw -Encoding UTF8
$global:checks=0
function Check([string]$Name,[bool]$Value){if(!$Value){throw ('FAIL '+$Name)};$global:checks++;Write-Output ('PASS '+$Name)}
function Get-CimInstance {param($ClassName,$Filter);[PSCustomObject]@{PathName=(Join-Path $global:app 'AgentFixture.ps1');StartName='EXAMPLE\preserved-monitor'}}
function Get-Service {
 param($Name)
 $value=[PSCustomObject]@{Status='Running'}
 $value|Add-Member ScriptMethod WaitForStatus {param($s,$t)}
 return $value
}
function Stop-Service {param($Name,$ErrorAction);$global:stops++}
function Start-Service {param($Name);$global:starts++}
foreach($case in @('success','validation-failure','wrong-package')){
 $global:fixture=Join-Path $suite $case;$global:app=Join-Path $fixture 'installed'
 $state=Join-Path $fixture 'state';$package=Join-Path $fixture 'package';$backup=Join-Path $fixture 'backups'
 $newApp=Join-Path $package 'app'
 New-Item -ItemType Directory -Path $app,$state,$newApp -Force|Out-Null
 [IO.File]::WriteAllText((Join-Path $app 'AgentFixture.ps1'),'# old binary',[Text.UTF8Encoding]::new($true))
 $body=@'
if($args[0] -eq '--version'){$global:LASTEXITCODE=0;'1.1.1';return}
$global:LASTEXITCODE=0
if($global:failValidation){$global:LASTEXITCODE=1}
'@
 [IO.File]::WriteAllText((Join-Path $newApp 'AgentFixture.ps1'),$body,[Text.UTF8Encoding]::new($true))
 $version=if($case -eq 'wrong-package'){'9.9.9'}else{'1.1.1'}
 @{components=@{windowsAgent=$version}}|ConvertTo-Json|Set-Content (Join-Path $package 'RELEASE.json') -Encoding UTF8
 $token=Join-Path $state 'collector.token';Set-Content $token 'isolated-test-token'
 @{tokenFile=$token}|ConvertTo-Json|Set-Content (Join-Path $state 'agent.json') -Encoding UTF8
 $beforeConfig=(Get-FileHash (Join-Path $state 'agent.json')).Hash;$beforeToken=(Get-FileHash $token).Hash
 $beforeApp=(Get-FileHash (Join-Path $app 'AgentFixture.ps1')).Hash
 $testSource=$source.Replace('#requires -RunAsAdministrator','').Replace('C:\Program Files\DBMonitor\Agent',$app).Replace('C:\ProgramData\DBMonitor\Agent-Backups',$backup).Replace('C:\ProgramData\DBMonitor\Agent',$state).Replace('DBMonitor.Agent.exe','AgentFixture.ps1')
 $scriptPath=Join-Path $fixture 'Upgrade.ps1';[IO.File]::WriteAllText($scriptPath,$testSource,[Text.UTF8Encoding]::new($true))
 $global:stops=0;$global:starts=0;$global:failValidation=$case -eq 'validation-failure';$failed=$false
 try{& $scriptPath -PackageDirectory $newApp}catch{$failed=$true}
 Check ($case+' expected result') ($failed -eq ($case -ne 'success'))
 Check ($case+' preserves configuration and token bytes') (((Get-FileHash (Join-Path $state 'agent.json')).Hash -eq $beforeConfig) -and ((Get-FileHash $token).Hash -eq $beforeToken))
 if($case -eq 'success'){
  Check 'installs new application' ((Get-FileHash (Join-Path $app 'AgentFixture.ps1')).Hash -eq (Get-FileHash (Join-Path $newApp 'AgentFixture.ps1')).Hash)
  Check 'backs up previous application' (@(Get-ChildItem $backup -Recurse -Filter AgentFixture.ps1|Where-Object{(Get-FileHash $_.FullName).Hash -eq $beforeApp}).Count -eq 1)
  Check 'restarts originally running service' ($starts -eq 1)
 }else{
  Check ($case+' preserves original application') ((Get-FileHash (Join-Path $app 'AgentFixture.ps1')).Hash -eq $beforeApp)
  if($case -eq 'wrong-package'){Check 'version mismatch never stops service' ($stops -eq 0)}
  else{Check 'failed validation restores running service' ($starts -eq 1)}
 }
}
Write-Output "$checks Windows upgrade checks passed; service and binary APIs mocked."
