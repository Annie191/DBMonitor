[CmdletBinding()]
param([string]$Dotnet='dotnet',[string]$OutputDirectory=(Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts'))
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
$output=[IO.Path]::GetFullPath($OutputDirectory)
$stamp=Get-Date -Format 'yyyyMMdd-HHmmss'
$package=Join-Path $output "DBMonitor-Agent-win-x64-$stamp"
New-Item -ItemType Directory -Path $package -Force | Out-Null
& $Dotnet publish (Join-Path $repo 'src\DBMonitor.Agent\DBMonitor.Agent.csproj') -c Release -r win-x64 --self-contained true -o (Join-Path $package 'app') --nologo
if($LASTEXITCODE -ne 0){throw 'Windows agent publish failed.'}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-WindowsAgent.ps1') -Destination (Join-Path $package 'Install-WindowsAgent.ps1')
Copy-Item -LiteralPath (Join-Path $repo 'config\agent.runtime.example.json') -Destination (Join-Path $package 'agent.example.json')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Collect-SqlInventory.ps1') -Destination (Join-Path $package 'Collect-SqlInventory.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Grant-MonitoringAccess.sql') -Destination (Join-Path $package 'Grant-MonitoringAccess.sql')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Get-WindowsNodeInfo.ps1') -Destination (Join-Path $package 'Get-WindowsNodeInfo.ps1')
Copy-Item -LiteralPath (Join-Path $repo 'docs\windows-agent-install.md') -Destination (Join-Path $package 'INSTALL.md')
Copy-Item -LiteralPath (Join-Path $repo 'docs\agent-onboarding-and-logs.md') -Destination (Join-Path $package 'ONBOARDING.md')
Copy-Item -LiteralPath (Join-Path $repo 'NOTICE.txt') -Destination (Join-Path $package 'NOTICE.txt')
$zip="$package.zip"
Compress-Archive -Path (Join-Path $package '*') -DestinationPath $zip -CompressionLevel Optimal
$hash=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
[IO.File]::WriteAllText("$zip.sha256",$hash,[Text.UTF8Encoding]::new($false))
Write-Output $zip
Write-Output "SHA256: $hash"
