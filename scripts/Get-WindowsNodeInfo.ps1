#requires -Version 5.1
[CmdletBinding()]
param([string]$OutputPath='.\windows-node-info.json')
$ErrorActionPreference='Stop'
$computer=Get-CimInstance Win32_ComputerSystem
$instanceKey='HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL'
$instances=@()
if (Test-Path -LiteralPath $instanceKey) {
    $properties=(Get-ItemProperty -LiteralPath $instanceKey).PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' }
    foreach ($property in $properties) {
        $tcpPath='HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\{0}\MSSQLServer\SuperSocketNetLib\Tcp\IPAll' -f $property.Value
        $tcp=Get-ItemProperty -LiteralPath $tcpPath -ErrorAction SilentlyContinue
        $instances += [pscustomobject]@{instanceName=$property.Name; configuredTcpPort=$tcp.TcpPort; dynamicTcpPort=$tcp.TcpDynamicPorts}
    }
}
$report=[ordered]@{
    observedAt=[DateTimeOffset]::UtcNow.ToString('o')
    computerName=$env:COMPUTERNAME
    domain=$computer.Domain
    partOfDomain=$computer.PartOfDomain
    ipv4=@(Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' } | Select-Object InterfaceAlias,IPAddress,PrefixLength)
    sqlServices=@(Get-Service | Where-Object { $_.Name -eq 'MSSQLSERVER' -or $_.Name -like 'MSSQL$*' } | Select-Object Name,Status)
    sqlInstances=$instances
    note='Registry values are hints, not proof of the active SQL listening port. No credentials collected or settings changed.'
}
$output=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
[IO.File]::WriteAllText($output,($report | ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
$report | ConvertTo-Json -Depth 6
Write-Host ('Saved: '+$output)
