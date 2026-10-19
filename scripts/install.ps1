# Installs Ponctuel for the current user (no admin rights needed):
#   - builds into %LOCALAPPDATA%\PonctuelBuild\release and copies it to %LOCALAPPDATA%\Ponctuel\bin
#   - registers toasts (AUMID) and the ponctuel:// URI scheme (HKCU)
#   - Task Scheduler: \Ponctuel\Agent at logon (restart on failure) and \Ponctuel\Watchdog every 5 min
#   - adds the bin folder to the user PATH (ponctuel.exe)
# The agent starts in SHADOW mode (DryRun=true): it decides and notifies but sends nothing (plan §12).
#   powershell -ExecutionPolicy Bypass -File scripts\install.ps1 [-NoBuild]
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $env:LOCALAPPDATA 'PonctuelBuild\release'
$data = Join-Path $env:LOCALAPPDATA 'Ponctuel'
$bin = Join-Path $data 'bin'

if (-not $NoBuild -or -not (Test-Path (Join-Path $source 'ponctuel-agent.exe'))) {
    & (Join-Path $PSScriptRoot 'build.ps1')
}

Write-Host '1/5 Deteniendo una instancia anterior...'
Get-ScheduledTask -TaskPath '\Ponctuel\' -ErrorAction SilentlyContinue | Stop-ScheduledTask -ErrorAction SilentlyContinue
Get-Process ponctuel-agent, ponctuel-watchdog -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

Write-Host "2/5 Copiando binarios a $bin..."
New-Item -ItemType Directory -Force $bin | Out-Null
robocopy $source $bin /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy falló ($LASTEXITCODE)" }

Write-Host '3/5 Registrando notificaciones y el esquema ponctuel://...'
& (Join-Path $bin 'ponctuel-agent.exe') --register | Out-Null

Write-Host '4/5 Registrando tareas programadas...'
$user = "$env:USERDOMAIN\$env:USERNAME"
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited

$agentSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskPath '\Ponctuel\' -TaskName 'Agent' -Force -Principal $principal -Settings $agentSettings `
    -Action (New-ScheduledTaskAction -Execute (Join-Path $bin 'ponctuel-agent.exe') -WorkingDirectory $bin) `
    -Trigger (New-ScheduledTaskTrigger -AtLogOn -User $user) `
    -Description 'Ponctuel: agente de check-in/check-out (residente en la sesión).' | Out-Null

$watchTrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5)
$watchLogon = New-ScheduledTaskTrigger -AtLogOn -User $user
$watchLogon.Delay = 'PT2M'
$watchSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 3) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskPath '\Ponctuel\' -TaskName 'Watchdog' -Force -Principal $principal -Settings $watchSettings `
    -Action (New-ScheduledTaskAction -Execute (Join-Path $bin 'ponctuel-watchdog.exe') -WorkingDirectory $bin) `
    -Trigger @($watchTrigger, $watchLogon) `
    -Description 'Ponctuel: verifica el latido del agente cada 5 minutos y lo levanta si hace falta.' | Out-Null

Write-Host '5/5 Agregando ponctuel.exe al PATH del usuario...'
$path = [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not ($path -split ';' | Where-Object { $_ -eq $bin })) {
    [Environment]::SetEnvironmentVariable('Path', ($path.TrimEnd(';') + ";$bin"), 'User')
    Write-Host '   (abrí una terminal nueva para usar "ponctuel")'
}

Start-ScheduledTask -TaskPath '\Ponctuel\' -TaskName 'Agent'
Write-Host ''
Write-Host 'Instalado. El agente arrancó en MODO SOMBRA (no envía nada).' -ForegroundColor Green
Write-Host 'Próximos pasos:'
Write-Host '  1. Iniciá sesión cuando aparezca el aviso (o: ponctuel login).'
Write-Host '  2. ponctuel doctor     -> todo en verde'
Write-Host '  3. Una semana en sombra: compará "ponctuel today --shadow" con tu jornada real.'
Write-Host '  4. ponctuel mode real  -> activación (fase 9).'
