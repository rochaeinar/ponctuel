# Builds the installer: one PonctuelSetup.exe that carries the whole app and installs it per user, without admin rights.
#   powershell -ExecutionPolicy Bypass -File scripts\package.ps1 [-SkipTests] [-NoBuild] [-Destination <carpeta>]
# Output: PonctuelSetup.exe in -Destination (default: OneDrive - Jalasoft\Installers\Ponctuel). Intermediate files stay in
# %LOCALAPPDATA%\PonctuelBuild, outside OneDrive like every build output.
param([switch]$SkipTests, [switch]$NoBuild,
    [string]$Destination = (Join-Path (Split-Path (Split-Path (Split-Path $PSScriptRoot))) 'Installers\Ponctuel'))
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$build = Join-Path $env:LOCALAPPDATA 'PonctuelBuild'
$release = Join-Path $build 'release'
$zip = Join-Path $build 'payload\ponctuel.zip'
$dist = Join-Path $build 'dist'

if (-not $NoBuild -or -not (Test-Path (Join-Path $release 'ponctuel-agent.exe'))) {
    & (Join-Path $PSScriptRoot 'build.ps1') -SkipTests:$SkipTests
}

Write-Host 'Empaquetando la aplicación...'
New-Item -ItemType Directory -Force (Split-Path $zip) | Out-Null
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($release, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host 'Compilando el instalador...'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
dotnet publish (Join-Path $root 'src\Ponctuel.Setup') -c Release -o $dist --nologo -v q "-p:PayloadZip=$zip"
if ($LASTEXITCODE -ne 0) { throw 'Falló la compilación del instalador' }
Get-ChildItem $dist -Exclude 'PonctuelSetup.exe' | Remove-Item -Recurse -Force
New-Item -ItemType Directory -Force $Destination | Out-Null
$exe = Move-Item (Join-Path $dist 'PonctuelSetup.exe') $Destination -Force -PassThru
Write-Host ("Instalador: {0} ({1:N0} MB)" -f $exe.FullName, ($exe.Length / 1MB)) -ForegroundColor Green
