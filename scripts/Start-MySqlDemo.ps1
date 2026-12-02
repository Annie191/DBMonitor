param([string]$MySqlHome,[switch]$Initialize)
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repo
$dotnet=Join-Path $repo '.local\dotnet\dotnet.exe'
if(-not (Test-Path -LiteralPath $dotnet)){$dotnet=(Get-Command dotnet -ErrorAction Stop).Source}
$runtime=Join-Path $repo '.local\mysql-demo'
$demo=Join-Path $repo 'tools\DBMonitor.MySqlDemo\bin\Release\net10.0\DBMonitor.MySqlDemo.dll'
if($Initialize){
 foreach($project in @('src\DBMonitor.Agent','src\DBMonitor.Receiver','src\DBMonitor.Portal','tools\DBMonitor.MySqlDemo')){
  & $dotnet build $project -c Release --nologo
  if($LASTEXITCODE -ne 0){throw "Build failed: $project"}
 }
 if(-not (Test-Path -LiteralPath $runtime)){& $dotnet $demo prepare;if($LASTEXITCODE -ne 0){throw 'Demo preparation failed'}}
}
if(-not (Test-Path -LiteralPath (Join-Path $runtime 'secrets.json'))){throw 'Run with -Initialize first.'}
if(-not $MySqlHome){$MySqlHome=Join-Path $repo '.local\mysql\mysql-8.4.7-winx64'}
$server=Join-Path $MySqlHome 'bin\mysqld.exe'
if(-not (Test-Path -LiteralPath $server)){throw 'Provide -MySqlHome pointing to an unpacked MySQL 8.4 Windows distribution.'}
$processes=@()
foreach($n in 1,2){
 $cnf=Join-Path $runtime "mysql-$n.cnf"
 $data=Join-Path $runtime "mysql-$n"
 $port=23305+$n
 $listener=Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
 if($listener){
  $owner=Get-CimInstance Win32_Process -Filter "ProcessId=$($listener[0].OwningProcess)"
  if($owner.ExecutablePath -ne $server -or $owner.CommandLine -notlike "*$cnf*"){throw "Port $port belongs to another process."}
 }else{
  if(-not (Test-Path -LiteralPath (Join-Path $data 'auto.cnf'))){
   if(-not $Initialize){throw 'MySQL data needs initialization; pass -Initialize.'}
   $init=Start-Process -FilePath $server -ArgumentList @("--defaults-file=`"$cnf`"",'--initialize-insecure') -PassThru -Wait -WindowStyle Hidden
   if($init.ExitCode -ne 0){throw "MySQL $n initialization failed. Preserve logs for inspection."}
  }
  Start-Process -FilePath $server -ArgumentList @("--defaults-file=`"$cnf`"",'--console') -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runtime "mysql-$n-stdout.log") -RedirectStandardError (Join-Path $runtime "mysql-$n-stderr.log") | Out-Null
 }
}
for($attempt=0;$attempt -lt 40;$attempt++){
 if((Get-NetTCPConnection -LocalPort 23306,23307 -State Listen -ErrorAction SilentlyContinue | Measure-Object).Count -eq 2){break}
 Start-Sleep -Milliseconds 500
}
$marker=Join-Path $runtime 'mysql-configured'
if(-not (Test-Path -LiteralPath $marker)){
 if(-not $Initialize){throw 'Run -Initialize to configure the isolated replication lab.'}
 & $dotnet $demo configure-mysql
 if($LASTEXITCODE -ne 0){throw 'MySQL configuration failed. Preserve existing state and inspect logs.'}
 Set-Content -LiteralPath $marker -Value 'Configured'
}
$secrets=Get-Content -LiteralPath (Join-Path $runtime 'secrets.json') -Raw | ConvertFrom-Json
$env:ASPNETCORE_Kestrel__Certificates__Default__Path=Join-Path $runtime 'server.pfx'
$env:ASPNETCORE_Kestrel__Certificates__Default__Password=$secrets.PfxPassword
try{
 foreach($component in @('Receiver','Portal')){
  $port=if($component -eq 'Receiver'){10081}else{8443}
  $dll=Join-Path $repo "src\DBMonitor.$component\bin\Release\net10.0\DBMonitor.$component.dll"
  if(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue){throw "Port $port already in use; stop the previous demo first."}
  $var="DBMONITOR_$($component.ToUpper())_CONFIG"
  Set-Item -Path "Env:$var" -Value (Join-Path $runtime "$($component.ToLower()).json")
  $p=Start-Process -FilePath $dotnet -ArgumentList @("`"$dll`"",'--urls',"https://localhost:$port") -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runtime "$component-stdout.log") -RedirectStandardError (Join-Path $runtime "$component-stderr.log")
  $processes+=@{id=$p.Id;component=$component;command=$dll}
  Remove-Item "Env:$var"
 }
 $agent=Join-Path $repo 'src\DBMonitor.Agent\bin\Release\net10.0\DBMonitor.Agent.dll'
 $p=Start-Process -FilePath $dotnet -ArgumentList @("`"$agent`"",'--config',"`"$(Join-Path $runtime 'agent.json')`"") -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $runtime 'Agent-stdout.log') -RedirectStandardError (Join-Path $runtime 'Agent-stderr.log')
 $processes+=@{id=$p.Id;component='Agent';command=$agent}
 $processes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runtime 'processes.json') -Encoding UTF8
}finally{
 Remove-Item Env:ASPNETCORE_Kestrel__Certificates__Default__Password -ErrorAction SilentlyContinue
 Remove-Item Env:ASPNETCORE_Kestrel__Certificates__Default__Path -ErrorAction SilentlyContinue
}
if(Test-Path -LiteralPath (Join-Path $runtime 'initial-targets-pending')){
 & $dotnet $demo activate-initial-targets
 if($LASTEXITCODE -ne 0){throw 'Initial targets remain pending. Check Agent connectivity, then run MySqlDemo activate-initial-targets.'}
}
Write-Output 'Demo started: https://localhost:8443/ ; user demo. Read the password from .local/mysql-demo/secrets.json locally. The local CA is .local/mysql-demo/ca.pem.'
