#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param([string]$PackageDirectory=(Join-Path $PSScriptRoot 'app'))
$ErrorActionPreference='Stop'
$root='C:\Program Files\DBMonitor\Agent'
$config='C:\ProgramData\DBMonitor\Agent\agent.json'
$service=Get-CimInstance Win32_Service -Filter "Name='DBMonitor.Agent'"
if(!$service -or $service.PathName -notlike '*C:\Program Files\DBMonitor\Agent\DBMonitor.Agent.exe*'){throw 'Expected Agent service is not installed'}
$source=(Resolve-Path -LiteralPath $PackageDirectory).Path
$root=(Resolve-Path -LiteralPath $root).Path
if($root -ne 'C:\Program Files\DBMonitor\Agent' -or $source -eq $root){throw 'Unexpected application directory'}
if((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Application directory must not be a reparse point'}
$version=& (Join-Path $source 'DBMonitor.Agent.exe') --version
$versionExit=$LASTEXITCODE
$release=Get-Content -LiteralPath (Join-Path (Split-Path -Parent $source) 'RELEASE.json') -Raw -Encoding UTF8|ConvertFrom-Json
if($versionExit -ne 0 -or $version.Trim() -ne $release.components.windowsAgent){throw 'Agent binary version differs from package manifest'}
$token=(Get-Content -LiteralPath $config -Encoding UTF8 -Raw|ConvertFrom-Json).tokenFile
$beforeConfig=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
$beforeToken=(Get-FileHash -LiteralPath $token -Algorithm SHA256).Hash
$backup=Join-Path 'C:\ProgramData\DBMonitor\Agent-Backups' (Get-Date -Format 'yyyyMMdd-HHmmss')
if(Test-Path -LiteralPath $backup){throw 'Backup already exists'}
New-Item -ItemType Directory -Path $backup|Out-Null
Get-ChildItem -LiteralPath $root -Force|Copy-Item -Destination $backup -Recurse
$running=(Get-Service DBMonitor.Agent).Status -eq 'Running'
Stop-Service DBMonitor.Agent
(Get-Service DBMonitor.Agent).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(45))
try {
 Get-ChildItem -LiteralPath $source -Force|Copy-Item -Destination $root -Recurse -Force
 & (Join-Path $root 'DBMonitor.Agent.exe') --config $config --validate-config
 if($LASTEXITCODE -ne 0){throw 'Upgraded configuration validation failed'}
 if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -ne $beforeConfig -or (Get-FileHash -LiteralPath $token -Algorithm SHA256).Hash -ne $beforeToken){throw 'Identity/configuration changed unexpectedly'}
 if($running){Start-Service DBMonitor.Agent;(Get-Service DBMonitor.Agent).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))}
}catch{
 Stop-Service DBMonitor.Agent -ErrorAction SilentlyContinue
 Get-ChildItem -LiteralPath $backup -Force|Copy-Item -Destination $root -Recurse -Force
 if($running){Start-Service DBMonitor.Agent}
 throw
}
Write-Output ('Upgrade complete. Original service identity, configuration and queue retained. Application backup: '+$backup)
Get-Service DBMonitor.Agent|Select-Object Name,Status,StartType
