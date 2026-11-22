#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess=$true,ConfirmImpact='Medium')]
param(
    [switch]$Purge,
    [string]$ConfirmPurge
)
$ErrorActionPreference='Stop'
$serviceName='DBMonitor.Agent'
$installPath='C:\Program Files\DBMonitor\Agent'
$statePath='C:\ProgramData\DBMonitor\Agent'
$configPath=Join-Path $statePath 'agent.json'
$receiptPath=Join-Path $statePath 'uninstall-state.json'

function Assert-AgentTree([string]$Path,[string]$Expected) {
    $full=[IO.Path]::GetFullPath($Path).TrimEnd('\')
    if($full -ne [IO.Path]::GetFullPath($Expected).TrimEnd('\') -or $full -eq [IO.Path]::GetPathRoot($full).TrimEnd('\')) {throw 'Unexpected removal target.'}
    $ancestor=$full
    while($ancestor) {
        if(Test-Path -LiteralPath $ancestor) {
            $item=Get-Item -LiteralPath $ancestor -Force
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw ('Reparse point in installation path: '+$ancestor)}
        }
        $parent=[IO.Directory]::GetParent($ancestor)
        $ancestor=if($parent){$parent.FullName}else{$null}
    }
    if(!(Test-Path -LiteralPath $full)){return}
    if(!(Get-Item -LiteralPath $full -Force).PSIsContainer){throw ('Expected a directory: '+$full)}
    $pending=[Collections.Generic.Stack[string]]::new();$pending.Push($full)
    while($pending.Count) {
        foreach($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw ('Reparse point inside installation: '+$item.FullName)}
            if($item.PSIsContainer){$pending.Push($item.FullName)}
        }
    }
}
function Remove-AgentTree([string]$Path,[string]$Expected) {
    Assert-AgentTree $Path $Expected
    if(Test-Path -LiteralPath $Path){Remove-Item -LiteralPath $Path -Recurse -Force}
}
function Write-UninstallReceipt([string]$Stage) {
    $record=[ordered]@{product='DBMonitor.Agent';version=$installedVersion;installPath=$installPath;statePath=$statePath;collectorId=$collectorId;serviceAccount=$serviceAccount;stage=$Stage;timeUtc=[DateTime]::UtcNow.ToString('o')}
    $temporary=$receiptPath+'.tmp'
    if(Test-Path -LiteralPath $temporary){throw 'A previous temporary uninstall receipt exists. Inspect it before retrying.'}
    [IO.File]::WriteAllText($temporary,($record|ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temporary -Destination $receiptPath -Force
}

if(-not [Environment]::Is64BitOperatingSystem -or -not [Environment]::Is64BitProcess){throw 'Use elevated 64-bit Windows PowerShell.'}
Assert-AgentTree $installPath $installPath
Assert-AgentTree $statePath $statePath
$removePaths=@($installPath);if($Purge){$removePaths+= $statePath}
foreach($path in $removePaths) {
    foreach($current in @($PSScriptRoot,(Get-Location).Path)) {
        if($current -eq $path -or $current.StartsWith($path+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Run the uninstaller from an extracted package outside the installation directories.'}
    }
}
$service=Get-CimInstance Win32_Service -Filter "Name='DBMonitor.Agent'"
if(!$service -and !(Test-Path -LiteralPath $installPath) -and !(Test-Path -LiteralPath $statePath)){Write-Output 'Agent service and installation directories are already absent.';return}
$receipt=$null
if(Test-Path -LiteralPath $receiptPath){
    $receipt=Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8|ConvertFrom-Json
    if($receipt.product -ne $serviceName -or $receipt.installPath -ne $installPath -or $receipt.statePath -ne $statePath){throw 'Uninstall receipt does not match this installation.'}
}
$installedVersion=if(Test-Path -LiteralPath (Join-Path $installPath 'DBMonitor.Agent.dll')){[Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $installPath 'DBMonitor.Agent.dll')).ProductVersion}elseif($receipt){$receipt.version}else{'unknown'}
if(!$installedVersion){$installedVersion='unknown'}
if($service) {
    $expectedExe=Join-Path $installPath 'DBMonitor.Agent.exe'
    if($service.PathName -notmatch '^"([^"]+)"\s+--config\s+"([^"]+)"\s*$' -or $Matches[1] -ne $expectedExe -or $Matches[2] -ne $configPath){throw 'Service executable/configuration paths differ from the standard installation. No service was stopped.'}
} elseif(!$receipt -and !(Test-Path -LiteralPath (Join-Path $installPath 'DBMonitor.Agent.dll'))) {
    throw 'No verified Agent service, application marker or uninstall receipt was found.'
}
if(!(Test-Path -LiteralPath $configPath)){throw 'Agent configuration is missing. Review the partial installation manually.'}
$config=Get-Content -LiteralPath $configPath -Raw -Encoding UTF8|ConvertFrom-Json
if($config.dataDirectory -ne (Join-Path $statePath 'data') -or $config.tokenFile -ne (Join-Path $statePath 'collector.token')){throw 'External/custom state paths detected. Review them manually before uninstalling.'}
if($config.enrollmentCodeFile -and $config.enrollmentCodeFile -ne (Join-Path $statePath 'enrollment.code')){throw 'Unexpected enrollment code path.'}
$collectorId=[string]$config.collectorId
if($collectorId.Length -gt 80 -or $collectorId -match '[\x00-\x1f]'){throw 'Invalid collector identity.'}
$serviceAccount=if($service){$service.StartName}elseif($receipt){$receipt.serviceAccount}else{''}
Write-Output ('Agent: '+$collectorId)
Write-Output ('Remove service: '+$serviceName)
foreach($path in $removePaths){Write-Output ('Remove directory: '+$path)}
if(!$Purge){Write-Output ('Keep configuration, token, queue and logs: '+$statePath)}
else {Write-Warning 'Purge permanently deletes this Agent identity, credentials, local queue and logs. Back up first.'}
Write-Output 'Domain accounts, service-logon rights, SQL permissions, Portal records, Windows event logs and external backups are retained.'
if($Purge -and !$WhatIfPreference -and $ConfirmPurge -cne 'DBMonitor.Agent'){throw 'For purge specify -ConfirmPurge DBMonitor.Agent.'}
if(!$PSCmdlet.ShouldProcess(($removePaths -join '; '),'Uninstall DBMonitor.Agent'+$(if($Purge){' and purge private state'}else{' (retain private state)'}))){return}
Write-UninstallReceipt 'planned'
if($service) {
    $controller=Get-Service -Name $serviceName
    try {
        if($controller.Status -ne 'Stopped'){Stop-Service -Name $serviceName -ErrorAction Stop;$controller.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(45))}
    } finally {$controller.Dispose()}
}
$running=Get-CimInstance Win32_Process -Filter "Name='DBMonitor.Agent.exe'" | Where-Object { $_.ExecutablePath -eq (Join-Path $installPath 'DBMonitor.Agent.exe') }
if($running){throw 'Agent is still running outside the stopped service. Stop that process normally before retrying.'}
if($service) {
    $deleted=Invoke-CimMethod -InputObject $service -MethodName Delete
    if($deleted.ReturnValue -ne 0){throw ('Service deletion failed with Windows code '+$deleted.ReturnValue+'. Program and private state are retained.')}
    for($attempt=0;$attempt -lt 20;$attempt++) {
        if(!(Get-CimInstance Win32_Service -Filter "Name='DBMonitor.Agent'")){break}
        Start-Sleep -Milliseconds 500
    }
    if(Get-CimInstance Win32_Service -Filter "Name='DBMonitor.Agent'"){throw 'Service is marked for deletion. Close Services/Event Viewer management windows and retry; files are retained.'}
}
Write-UninstallReceipt 'service_removed'
Remove-AgentTree $installPath $installPath
if($Purge){Remove-AgentTree $statePath $statePath;Write-Output 'Uninstall complete. Local Agent identity and private state removed.'}
else {Write-UninstallReceipt 'uninstalled_data_retained';Write-Output 'Uninstall complete. Private state retained for controlled recovery.'}
Write-Output 'In Portal, disable this Agent and review the preferred/backup assignments for affected targets.'
