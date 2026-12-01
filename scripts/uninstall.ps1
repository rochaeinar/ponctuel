# Removes tasks, registration, binaries and the PATH entry. Data (logs, history, token) is kept unless -RemoveData.
#   powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 [-RemoveData]
param([switch]$RemoveData)
$ErrorActionPreference = 'Stop'
$data = Join-Path $env:LOCALAPPDATA 'Ponctuel'
$bin = Join-Path $data 'bin'

Get-ScheduledTask -TaskPath '\Ponctuel\' -ErrorAction SilentlyContinue | ForEach-Object {
    Stop-ScheduledTask -TaskPath $_.TaskPath -TaskName $_.TaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskPath $_.TaskPath -TaskName $_.TaskName -Confirm:$false
}
Get-Process ponctuel-agent, ponctuel-watchdog -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

if (Test-Path (Join-Path $bin 'ponctuel-agent.exe')) { & (Join-Path $bin 'ponctuel-agent.exe') --unregister | Out-Null }

$path = [Environment]::GetEnvironmentVariable('Path', 'User')
[Environment]::SetEnvironmentVariable('Path', (($path -split ';' | Where-Object { $_ -and $_ -ne $bin }) -join ';'), 'User')

# Left by PonctuelSetup.exe: Start menu shortcut and the "Aplicaciones instaladas" entry.
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'Ponctuel.lnk') -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Ponctuel' -Recurse -ErrorAction SilentlyContinue

if (Test-Path $bin) { Remove-Item $bin -Recurse -Force }
if ($RemoveData -and (Test-Path $data)) { Remove-Item $data -Recurse -Force }
Write-Host ('Desinstalado.' + $(if ($RemoveData) { ' Datos borrados.' } else { " Datos conservados en $data." })) -ForegroundColor Green
Start-Sleep -Seconds 3 # launched from "Aplicaciones instaladas": leave the result readable
