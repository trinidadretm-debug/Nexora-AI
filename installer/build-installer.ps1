<#
  Compila Nexora AI en Release y genera el instalador.

  La versión vive en un solo sitio: <Version> de NexoraAI.csproj. Para publicar una mejora:
    .\installer\build-installer.ps1                # incrementa patch automaticamente
    .\installer\build-installer.ps1 -Bump minor    # 1.0.1 -> 1.1.0  (funciones nuevas)
    .\installer\build-installer.ps1 -Bump major    # 1.1.0 -> 2.0.0  (cambios grandes)
  Resultado: installer\output\NexoraAI-Setup-<versión>-x64.exe
#>
param(
    [ValidateSet('patch', 'minor', 'major')][string]$Bump = 'patch',
    [switch]$NoRestore,
    [switch]$SkipIcons
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..").Path
$csproj = Join-Path $root 'NexoraAI.csproj'
$manifest = Join-Path $root 'Package.appxmanifest'

# ---- Versión ----
$text = [IO.File]::ReadAllText($csproj)
if ($text -notmatch '<Version>(\d+)\.(\d+)\.(\d+)</Version>') { throw 'No se encontró <Version>x.y.z</Version> en NexoraAI.csproj.' }
[int]$major = $Matches[1]; [int]$minor = $Matches[2]; [int]$patch = $Matches[3]
switch ($Bump) {
    'patch' { $patch++ }
    'minor' { $minor++; $patch = 0 }
    'major' { $major++; $minor = 0; $patch = 0 }
}
$version = "$major.$minor.$patch"
[IO.File]::WriteAllText($csproj, ($text -replace '<Version>\d+\.\d+\.\d+</Version>', "<Version>$version</Version>"))
$m = [IO.File]::ReadAllText($manifest)
[IO.File]::WriteAllText($manifest, ($m -replace '(<Identity[^>]*?Version=")\d+\.\d+\.\d+\.\d+(")', "`${1}$version.0`${2}"))
Write-Host "Versión subida a $version" -ForegroundColor Cyan

# ---- Iconos ----
if (-not $SkipIcons) { powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'tools\make-icons.ps1') | Out-Host }

# ---- Publicación Release (autocontenida: incluye .NET y Windows App SDK, sin requisitos previos) ----
$publish = Join-Path $PSScriptRoot 'publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
Write-Host "Publicando Nexora AI $version (Release, x64)..." -ForegroundColor Cyan
$publishOptions = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-nologo', '-v', 'q',
    '-p:Platform=x64', '-p:WindowsPackageType=None', '-p:WindowsAppSDKSelfContained=true',
    '-p:EnableMsixTooling=false', '-p:EnableWinAppRunSupport=false',
    '-p:PublishReadyToRun=true', '-p:PublishTrimmed=false', '-p:DebugType=none', '-o', $publish)
if ($NoRestore) { $publishOptions += '--no-restore' }
dotnet publish $csproj @publishOptions
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish falló.' }

# ---- Instalador ----
$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'No se encontró Inno Setup 6 (ISCC.exe). Instálalo con: winget install JRSoftware.InnoSetup' }
& $iscc /Q "/DAppVersion=$version" (Join-Path $PSScriptRoot 'NexoraAI.iss')
if ($LASTEXITCODE -ne 0) { throw 'La compilación del instalador falló.' }

$setup = Join-Path $PSScriptRoot "output\NexoraAI-Setup-$version-x64.exe"
Write-Host "Instalador listo: $setup ($([Math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)" -ForegroundColor Green
