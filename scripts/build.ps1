# Builds, tests and publishes the three executables (self-contained, plan §3.1) into %LOCALAPPDATA%\PonctuelBuild\release
# (outside OneDrive, like every build output: see ArtifactsPath in Directory.Build.props).
#   powershell -ExecutionPolicy Bypass -File scripts\build.ps1 [-SkipTests]
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $env:LOCALAPPDATA 'PonctuelBuild\release'

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'tests\Ponctuel.Tests') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Las pruebas fallaron: no se publica.' }
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
foreach ($project in 'Ponctuel.Agent', 'Ponctuel.Cli', 'Ponctuel.Watchdog') {
    dotnet publish (Join-Path $root "src\$project") -c Release -r win-x64 --self-contained true -o $out --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Falló la publicación de $project" }
}
Write-Host "Publicado en $out" -ForegroundColor Green
Get-ChildItem $out -Filter 'ponctuel*.exe' | Select-Object Name, Length
