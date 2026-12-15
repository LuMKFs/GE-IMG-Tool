# Build LPGS core and deploy it to the app output folders.
# Usage:
#   .\scripts\build-lpgs-core.ps1
#   .\scripts\build-lpgs-core.ps1 -Configuration Debug
#   .\scripts\build-lpgs-core.ps1 -Publish
#
# ASCII only on purpose: Windows PowerShell 5.1 reads BOM-less UTF-8 as ANSI
# and mangles non-ASCII string literals.

param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent   # scripts\ -> app\ -> repo root
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

$app  = Join-Path $repo 'GE_IMG_TOOL_WPF_fluent'
$core = Join-Path $repo 'LPGS_Core\LPGS.Core.csproj'

Write-Host "[1/3] build LPGS.Core ($Configuration) ..." -ForegroundColor Cyan
& $dotnet build $core -c $Configuration | Select-String -Pattern ': error|Build succeeded|error'
if ($LASTEXITCODE -ne 0) { throw "LPGS.Core build failed" }

$dll = Join-Path $repo "LPGS_Core\bin\$Configuration\net10.0-windows\LPGS.Core.dll"
if (-not (Test-Path $dll)) { throw "artifact not found: $dll" }
$ver = (Get-Item $dll).VersionInfo.FileVersion
Write-Host ("      artifact: {0} ({1} KB, v{2})" -f $dll, [math]::Round((Get-Item $dll).Length/1KB), $ver)

Write-Host "[2/3] deploy to app output folders ..." -ForegroundColor Cyan
$targets = @()
foreach ($cfg in @('Debug', 'Release')) {
    $out = Join-Path $app "bin\$cfg\net10.0-windows\win-x64"
    if (Test-Path $out) { $targets += $out }
}
if ($Publish) {
    $pub = Join-Path $app "bin\$Configuration\net10.0-windows\win-x64\publish"
    if (Test-Path $pub) { $targets += $pub }
}
if ($targets.Count -eq 0) { throw "no app output folder found; build GE_IMG_Tool.WPF first" }

foreach ($t in $targets) {
    $lpgs = Join-Path $t 'lpgs'
    New-Item -ItemType Directory -Force -Path $lpgs | Out-Null
    Copy-Item $dll $lpgs -Force
    Write-Host "      -> $lpgs"
}

Write-Host "[3/3] verify host loads it ..." -ForegroundColor Cyan
$exe = Join-Path $app "bin\$Configuration\net10.0-windows\win-x64\GE_IMG_Tool.exe"
if (Test-Path $exe) {
    $out = & $exe info 2>&1 | Out-String
    $i = $out.IndexOf('lpgs_core:')
    if ($i -ge 0) { ($out.Substring($i) -split "`n" | Select-Object -First 6) -join "`n" }
    Write-Host ''
    Write-Host "parity check (optional):" -ForegroundColor DarkGray
    Write-Host ("  & '{0}' lpgs.parity --session <session> --shapes 400 --seed 12345" -f $exe) -ForegroundColor DarkGray
}

Write-Host "done." -ForegroundColor Green
