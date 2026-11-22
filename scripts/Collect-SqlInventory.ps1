#requires -Version 5.1
<#
.SYNOPSIS
Read-only SQL / Always On discovery using the current Windows identity.
.DESCRIPTION
Runs bounded SELECT statements; never creates logins or changes SQL configuration.
Run on a domain Windows host, once for each physical SQL instance.
Output can contain internal topology. It contains no passwords or query text.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$SqlInstance,
    [string]$OutputPath = '.\sql-inventory.json',
    [switch]$TrustServerCertificate
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Data
$builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
$builder['Data Source'] = $SqlInstance
$builder['Initial Catalog'] = 'master'
$builder['Integrated Security'] = $true
$builder['Encrypt'] = $true
$builder['TrustServerCertificate'] = [bool]$TrustServerCertificate
$builder['Connect Timeout'] = 5
$builder['Application Name'] = 'SQLMonitor-ReadOnlyInventory'
$connection = New-Object System.Data.SqlClient.SqlConnection($builder.ConnectionString)

$queries = [ordered]@{
    instance = @'
SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS server_name,
       CONVERT(nvarchar(128), SERVERPROPERTY('MachineName')) AS machine_name,
       CONVERT(nvarchar(128), SERVERPROPERTY('ComputerNamePhysicalNetBIOS')) AS physical_host,
       CONVERT(nvarchar(128), SERVERPROPERTY('InstanceName')) AS instance_name,
       CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')) AS product_version,
       CONVERT(nvarchar(128), SERVERPROPERTY('Edition')) AS edition,
       CONVERT(int, SERVERPROPERTY('IsHadrEnabled')) AS is_hadr_enabled,
       CONVERT(int, SERVERPROPERTY('IsClustered')) AS is_clustered,
       SYSDATETIMEOFFSET() AS sql_time;
'@
    connection = @'
SELECT net_transport, auth_scheme, encrypt_option, local_net_address, local_tcp_port
FROM sys.dm_exec_connections WHERE session_id = @@SPID;
'@
    permissions = @'
SELECT SUSER_SNAME() AS effective_login,
       HAS_PERMS_BY_NAME(NULL, 'SERVER', 'VIEW SERVER STATE') AS view_server_state,
       HAS_PERMS_BY_NAME(NULL, 'SERVER', 'VIEW SERVER PERFORMANCE STATE') AS view_server_performance_state,
       HAS_PERMS_BY_NAME(NULL, 'SERVER', 'VIEW ANY DEFINITION') AS view_any_definition,
       HAS_PERMS_BY_NAME(NULL, 'SERVER', 'VIEW ANY DATABASE') AS view_any_database;
'@
    availability_groups = @'
SELECT group_id, name, cluster_type_desc, automated_backup_preference_desc,
       basic_features, is_distributed
FROM sys.availability_groups;
'@
    replicas = @'
SELECT ar.group_id, ag.name AS ag_name, ar.replica_id, ar.replica_server_name,
       ar.endpoint_url, ar.availability_mode_desc, ar.failover_mode_desc,
       ar.secondary_role_allow_connections_desc, ar.primary_role_allow_connections_desc,
       ar.read_only_routing_url
FROM sys.availability_replicas AS ar
LEFT JOIN sys.availability_groups AS ag ON ag.group_id = ar.group_id;
'@
    replica_states = @'
SELECT group_id, replica_id, is_local, role_desc, operational_state_desc,
       connected_state_desc, recovery_health_desc, synchronization_health_desc,
       last_connect_error_number, last_connect_error_timestamp
FROM sys.dm_hadr_availability_replica_states;
'@
    ag_databases = @'
SELECT group_id, group_database_id, database_name
FROM sys.availability_databases_cluster;
'@
    database_replica_states = @'
SELECT drs.group_id, drs.replica_id, drs.group_database_id,
       adc.database_name, drs.is_local, drs.is_primary_replica,
       drs.synchronization_state_desc, drs.synchronization_health_desc,
       drs.database_state_desc, drs.is_suspended, drs.suspend_reason_desc,
       drs.log_send_queue_size, drs.log_send_rate, drs.redo_queue_size, drs.redo_rate,
       drs.last_commit_time, drs.last_hardened_time, drs.last_received_time
FROM sys.dm_hadr_database_replica_states AS drs
LEFT JOIN sys.availability_databases_cluster AS adc
  ON adc.group_database_id = drs.group_database_id AND adc.group_id = drs.group_id;
'@
    listeners = @'
SELECT group_id, listener_id, dns_name, port, is_conformant
FROM sys.availability_group_listeners;
'@
    listener_addresses = @'
SELECT listener_id, ip_address, ip_subnet_mask, network_subnet_ip,
       network_subnet_prefix_length, is_dhcp, state_desc
FROM sys.availability_group_listener_ip_addresses;
'@
    cluster = @'
SELECT cluster_name, quorum_type_desc, quorum_state_desc FROM sys.dm_hadr_cluster;
'@
    cluster_members = @'
SELECT member_name, member_type_desc, member_state_desc,
       number_of_quorum_votes FROM sys.dm_hadr_cluster_members;
'@
    databases = @'
SELECT database_id, name, state_desc, recovery_model_desc,
       is_read_only, is_query_store_on, containment_desc
FROM sys.databases;
'@
    performance_capability = @'
SELECT sqlserver_start_time, cpu_count, physical_memory_kb FROM sys.dm_os_sys_info;
'@
}

$report = [ordered]@{
    schema_version = 1
    collected_at_utc = [DateTimeOffset]::UtcNow.ToString('o')
    collector_host = $env:COMPUTERNAME
    sql_target = $SqlInstance
    certificate_validation = (-not [bool]$TrustServerCertificate)
    read_only = $true
    notes = @(
        'Run on every replica. Secondary visibility differs from primary visibility.',
        'Empty rows do not prove absence when metadata permissions are limited.',
        'Listener SQL port must not be confused with the HADR endpoint port.',
        'This file may contain confidential internal topology; do not publish it.'
    )
    results = [ordered]@{}
}

try {
    $machine = Get-CimInstance Win32_ComputerSystem -ErrorAction Stop
    $report['domain_context'] = @{domain = $machine.Domain; part_of_domain = $machine.PartOfDomain}
} catch {
    $report['domain_context'] = @{status = 'unavailable'}
}

$connected = $false
try {
    $connection.Open()
    $connected = $true
    $report['connection_status'] = 'connected'
    foreach ($entry in $queries.GetEnumerator()) {
        $command = $connection.CreateCommand()
        $command.CommandText = $entry.Value
        $command.CommandTimeout = 10
        $reader = $null
        try {
            $reader = $command.ExecuteReader()
            $rows = [System.Collections.Generic.List[object]]::new()
            while ($reader.Read()) {
                $row = [ordered]@{}
                for ($i = 0; $i -lt $reader.FieldCount; $i++) {
                    $value = $reader.GetValue($i)
                    if ($value -is [DBNull]) { $value = $null }
                    elseif ($value -is [Guid]) { $value = $value.ToString() }
                    elseif ($value -is [DateTimeOffset]) { $value = $value.ToString('o') }
                    elseif ($value -is [DateTime]) { $value = $value.ToString('o') }
                    $row[$reader.GetName($i)] = $value
                }
                $rows.Add([pscustomobject]$row)
            }
            $report.results[$entry.Key] = @{status = 'ok'; row_count = $rows.Count; rows = @($rows.ToArray())}
        } catch {
            $report.results[$entry.Key] = @{
                status = 'error'
                error_type = $_.Exception.GetType().Name
                error_number = $(if ($_.Exception -is [System.Data.SqlClient.SqlException]) { $_.Exception.Number } else { $null })
                message = $_.Exception.Message
            }
        } finally {
            if ($null -ne $reader) { $reader.Dispose() }
            $command.Dispose()
        }
    }
} catch {
    $report['connection_status'] = 'failed'
    $report['connection_error'] = @{error_type = $_.Exception.GetType().Name; message = $_.Exception.Message}
} finally {
    $connection.Dispose()
}

$resolvedOutput = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$parentDirectory = Split-Path -Parent $resolvedOutput
if (-not (Test-Path -LiteralPath $parentDirectory)) {
    New-Item -ItemType Directory -Path $parentDirectory -Force | Out-Null
}
$json = $report | ConvertTo-Json -Depth 12
[System.IO.File]::WriteAllText($resolvedOutput, $json, [System.Text.UTF8Encoding]::new($false))
$errors = @($report.results.Values | Where-Object { $_.status -eq 'error' }).Count
Write-Host ('Inventory saved: {0}' -f $resolvedOutput)
Write-Host ('Connected: {0}; failed queries: {1}. Review JSON status and visibility notes.' -f $connected, $errors)
if (-not $connected) { exit 2 }
if ($errors -gt 0) { exit 1 }
