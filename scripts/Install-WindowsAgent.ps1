#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ConfigFile,
    [string]$TokenFile,
    [string]$EnrollmentCodeFile,
    [System.Management.Automation.PSCredential]$ServiceCredential,
    [string]$GmsaAccount,
    [string]$PackageDirectory = (Join-Path $PSScriptRoot 'app')
)
$ErrorActionPreference='Stop'
$serviceName='DBMonitor.Agent'
$installPath='C:\Program Files\DBMonitor\Agent'
$configPath='C:\ProgramData\DBMonitor\Agent'
if (Get-Service -Name $serviceName -ErrorAction SilentlyContinue) { throw 'Agent is already installed. This first-install script will not overwrite an existing service.' }
if (Test-Path -LiteralPath $installPath) { throw 'Install directory already exists. Review it before installing; nothing has been deleted.' }
if (Test-Path -LiteralPath $configPath) { throw 'Agent data directory already exists. Preserve existing configuration before installation.' }
$source=(Resolve-Path -LiteralPath $PackageDirectory).Path
$sourceConfig=(Resolve-Path -LiteralPath $ConfigFile).Path
if ([bool]$TokenFile -eq [bool]$EnrollmentCodeFile) { throw 'Specify exactly one: TokenFile (manual registration) or EnrollmentCodeFile (approval required).' }
if ($TokenFile) { $sourceToken=(Resolve-Path -LiteralPath $TokenFile).Path }
if ($EnrollmentCodeFile) { $sourceCode=(Resolve-Path -LiteralPath $EnrollmentCodeFile).Path }
if (-not (Test-Path -LiteralPath (Join-Path $source 'DBMonitor.Agent.exe'))) { throw 'Self-contained Windows agent binary is missing.' }
if ($GmsaAccount) {
    if (-not $GmsaAccount.EndsWith('$')) { throw 'A gMSA account name must end in $.' }
    if ($ServiceCredential) { throw 'Specify a gMSA OR a normal domain credential.' }
    $ServiceCredential=[PSCredential]::new($GmsaAccount,[Security.SecureString]::new())
}
if (-not $ServiceCredential) { $ServiceCredential=Get-Credential -Message 'Domain service identity used for SQL Windows authentication. Credentials are stored by Windows SCM, not in agent.json.' }
if (-not $ServiceCredential) { throw 'A Windows service identity is required.' }
$account=$ServiceCredential.UserName
$identity=[Security.Principal.NTAccount]::new($account)
$sid=$identity.Translate([Security.Principal.SecurityIdentifier])
$config=Get-Content -LiteralPath $sourceConfig -Raw -Encoding UTF8 | ConvertFrom-Json
$config.tokenFile=Join-Path $configPath 'collector.token'
$config.dataDirectory=Join-Path $configPath 'data'
if ($EnrollmentCodeFile) {
    $code=(Get-Content -LiteralPath $sourceCode -Raw).Trim()
    if ($code -notmatch '^[a-fA-F0-9]{64}$') { throw 'Enrollment code format is invalid.' }
    $bytes=New-Object byte[] 32
    $rng=[Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $token=([BitConverter]::ToString($bytes)).Replace('-','').ToLowerInvariant()
    $config | Add-Member -NotePropertyName collectorId -NotePropertyValue ('agent-'+[Guid]::NewGuid().ToString('N')) -Force
    $config | Add-Member -NotePropertyName enrollmentCodeFile -NotePropertyValue (Join-Path $configPath 'enrollment.code') -Force
    $config | Add-Member -NotePropertyName managedConfiguration -NotePropertyValue $true -Force
    $config | Add-Member -NotePropertyName targets -NotePropertyValue @() -Force
} else {
    $token=(Get-Content -LiteralPath $sourceToken -Raw).Trim()
    $config.PSObject.Properties.Remove('enrollmentCodeFile')
}
if ($token.Length -lt 32 -or $token -match '\s') { throw 'Collector token must be a single value of at least 32 characters.' }

# Grant only SeServiceLogonRight to the selected service identity. Domain policy can override it.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.ComponentModel;
public static class ServiceLogonRight {
 [StructLayout(LayoutKind.Sequential)] struct Attr {public uint Length;public IntPtr Root;public IntPtr Name;public uint Flags;public IntPtr Descriptor;public IntPtr Qos;}
 [StructLayout(LayoutKind.Sequential)] struct LsaString {public ushort Length;public ushort MaximumLength;public IntPtr Buffer;}
 [DllImport("advapi32.dll")] static extern uint LsaOpenPolicy(IntPtr name,ref Attr attr,uint access,out IntPtr handle);
 [DllImport("advapi32.dll")] static extern uint LsaAddAccountRights(IntPtr handle,byte[] sid,LsaString[] rights,uint count);
 [DllImport("advapi32.dll")] static extern uint LsaClose(IntPtr handle);
 [DllImport("advapi32.dll")] static extern int LsaNtStatusToWinError(uint status);
 public static void Grant(byte[] sid) {
  var attr=new Attr();attr.Length=(uint)Marshal.SizeOf(typeof(Attr));IntPtr handle;
  uint status=LsaOpenPolicy(IntPtr.Zero,ref attr,0x810,out handle);
  if(status!=0)throw new Win32Exception(LsaNtStatusToWinError(status));
  string right="SeServiceLogonRight";IntPtr buffer=Marshal.StringToHGlobalUni(right);
  try{var value=new LsaString{Length=(ushort)(right.Length*2),MaximumLength=(ushort)((right.Length+1)*2),Buffer=buffer};status=LsaAddAccountRights(handle,sid,new[]{value},1);if(status!=0)throw new Win32Exception(LsaNtStatusToWinError(status));}
  finally{Marshal.FreeHGlobal(buffer);LsaClose(handle);}
 }
}
'@
New-Item -ItemType Directory -Path $installPath -Force | Out-Null
New-Item -ItemType Directory -Path $configPath -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $configPath 'data') -Force | Out-Null

function Set-AgentAcl([string]$Path,[string]$ServiceRights) {
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    foreach($entry in @(@{id='S-1-5-18';rights='FullControl'},@{id='S-1-5-32-544';rights='FullControl'},@{id=$sid.Value;rights=$ServiceRights})) {
        $entrySid=[Security.Principal.SecurityIdentifier]::new($entry.id)
        $rule=[Security.AccessControl.FileSystemAccessRule]::new($entrySid,$entry.rights,'ContainerInherit,ObjectInherit','None','Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
Set-AgentAcl $installPath 'ReadAndExecute'
Set-AgentAcl $configPath 'ReadAndExecute'
Set-AgentAcl (Join-Path $configPath 'data') 'Modify'
Copy-Item -Path (Join-Path $source '*') -Destination $installPath -Recurse
[IO.File]::WriteAllText((Join-Path $configPath 'agent.json'),($config | ConvertTo-Json -Depth 10),[Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $configPath 'collector.token'),$token,[Text.UTF8Encoding]::new($false))
if ($EnrollmentCodeFile) { [IO.File]::WriteAllText((Join-Path $configPath 'enrollment.code'),$code,[Text.UTF8Encoding]::new($false)); $code=$null }
$token=$null
& (Join-Path $installPath 'DBMonitor.Agent.exe') --config (Join-Path $configPath 'agent.json') --validate-config
if ($LASTEXITCODE -ne 0) { throw 'Configuration validation failed. No service was created. Review the preserved installation files.' }
$sidBytes=New-Object byte[] $sid.BinaryLength
$sid.GetBinaryForm($sidBytes,0)
[ServiceLogonRight]::Grant($sidBytes)
if (-not [Diagnostics.EventLog]::SourceExists('DBMonitor.Agent')) {
    New-EventLog -LogName Application -Source 'DBMonitor.Agent'
}
$binary='"{0}" --config "{1}"' -f (Join-Path $installPath 'DBMonitor.Agent.exe'),(Join-Path $configPath 'agent.json')
New-Service -Name $serviceName -DisplayName 'DB Monitor SQL Server Agent' -BinaryPathName $binary -Credential $ServiceCredential -StartupType Automatic -Description 'Read-only SQL Server collection with Windows integrated authentication.' | Out-Null
& sc.exe failure $serviceName reset= 86400 actions= restart/15000/restart/30000/restart/60000 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Service was created, but recovery configuration failed. Inspect the service before starting it.' }
Start-Service -Name $serviceName
Get-Service -Name $serviceName | Select-Object Name,Status,StartType
Write-Host 'Service installed. A Running state does not prove SQL permissions or receiver connectivity; check /api/v1/latest and Event Viewer.'
if ($EnrollmentCodeFile) { Write-Host ('Waiting for Portal approval. Verify this collector ID in the pending list: '+$config.collectorId) }
