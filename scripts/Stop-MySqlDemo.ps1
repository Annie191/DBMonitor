$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $repo
$runtime=Join-Path $repo '.local\mysql-demo'
$manifest=Join-Path $runtime 'processes.json'
if(Test-Path -LiteralPath $manifest){
 $processes=Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
 foreach($entry in @($processes)){
  $process=Get-CimInstance Win32_Process -Filter "ProcessId=$($entry.id)" -ErrorAction SilentlyContinue
  if($process -and $process.CommandLine -and $process.CommandLine.Contains($entry.command)){Stop-Process -Id $entry.id -ErrorAction Stop}
 }
}
$dotnet=Join-Path $repo '.local\dotnet\dotnet.exe'
if(-not (Test-Path -LiteralPath $dotnet)){$dotnet=(Get-Command dotnet -ErrorAction Stop).Source}
& $dotnet tools\DBMonitor.MySqlDemo\bin\Release\net10.0\DBMonitor.MySqlDemo.dll shutdown-mysql
Write-Output 'Stopped local demo; configuration, credentials, databases and logs retained.'
