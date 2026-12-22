<#
.SYNOPSIS
    Compila il pacchetto Release portabile (.zip) e l'installer Windows (.exe tramite Inno Setup 6) per KHvision.

.DESCRIPTION
    1. Legge <Version> automaticamente da Directory.Build.props (senza mai modificarlo) e ricava la versione numerica Windows X.Y.Z.W.
    2. Verifica la presenza delle 5 DLL FFmpeg 8.1 LGPL in native/ffmpeg/.
    3. Esegue dotnet publish self-contained win-x64 in dist/publish/win-x64/ (staging pulito).
    4. Copia native/ffmpeg/*.dll e i soli asset brand usati a runtime in dist/publish/win-x64/ verificando tutti i file essenziali.
    5. Genera sempre lo zip portabile dist/<version>/KHvision-<version>-portable-win-x64.zip.
    6. Cerca automaticamente ISCC.exe (Inno Setup 6): se presente compila installer/KHvision.iss generando
       dist/<version>/KHvision-Setup-<version>-win-x64.exe; altrimenti completa la build portabile e mostra il comando winget.
    7. Genera dist/<version>/SHA256SUMS.txt con gli hash SHA-256 di tutti gli artefatti creati.
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$PropsPath = Join-Path $RepoRoot 'Directory.Build.props'
$AppCsproj = Join-Path $RepoRoot 'src\KHvision.App\KHvision.App.csproj'
$FfmpegSourceDir = Join-Path $RepoRoot 'native\ffmpeg'
$BrandingSourceDir = Join-Path $RepoRoot 'assets\branding'
$DistDir = Join-Path $RepoRoot 'dist'
$PublishDir = Join-Path $DistDir 'publish\win-x64'
$IssPath = Join-Path $RepoRoot 'installer\KHvision.iss'

$RequiredFfmpegDlls = @(
    'avcodec-62.dll',
    'avformat-62.dll',
    'avutil-60.dll',
    'swscale-9.dll',
    'swresample-6.dll'
)

$RequiredBrandingFiles = @(
    'khvision.ico',
    'windows_app_icon.png',
    'logo_white_trimmed.png'
)

# 1. Legge <Version> da Directory.Build.props (sola lettura)
if (-not (Test-Path $PropsPath)) {
    throw "File Directory.Build.props non trovato in: $PropsPath"
}

[xml]$propsXml = Get-Content -Path $PropsPath -Encoding UTF8
$versionNode = $propsXml.SelectSingleNode('/Project/PropertyGroup/Version')
if (-not $versionNode -or [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
    throw "Impossibile leggere <Version> da Directory.Build.props."
}

function ConvertTo-WindowsNumericVersion {
    param(
        [Parameter(Mandatory)]
        [string]$SemVer
    )

    $core = ($SemVer -split '[-+]', 2)[0].Trim()
    if ($core -notmatch '^\d+(\.\d+){0,3}$') {
        throw "Formato <Version> non valido per VersionInfoVersion Windows: '$SemVer' (atteso X.Y.Z[-prerelease])."
    }

    $parts = [System.Collections.Generic.List[int]]::new()
    foreach ($segment in ($core -split '\.')) {
        $value = [int]$segment
        if ($value -lt 0 -or $value -gt 65535) {
            throw "Componente versione fuori intervallo Windows (0-65535) in '$SemVer': $value"
        }
        $parts.Add($value)
    }

    while ($parts.Count -lt 4) {
        $parts.Add(0)
    }

    return ($parts -join '.')
}

$Version = $versionNode.InnerText.Trim()
$NumericVersion = ConvertTo-WindowsNumericVersion -SemVer $Version
$ReleaseDir = Join-Path $DistDir $Version

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host " KHvision Build & Packaging Pipeline  |  v$Version ($NumericVersion, win-x64)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# 2. Verifica le 5 DLL FFmpeg 8.1 LGPL in native/ffmpeg/
$missingDlls = @()
foreach ($dll in $RequiredFfmpegDlls) {
    if (-not (Test-Path (Join-Path $FfmpegSourceDir $dll))) {
        $missingDlls += $dll
    }
}

if ($missingDlls.Count -gt 0) {
    Write-Host ''
    Write-Host '[ERRORE] DLL FFmpeg 8.1 LGPL mancanti in native/ffmpeg/:' -ForegroundColor Red
    foreach ($dll in $missingDlls) {
        Write-Host "         - $dll" -ForegroundColor Red
    }
    Write-Host ''
    Write-Host 'Esegui prima lo script di setup FFmpeg:' -ForegroundColor Yellow
    Write-Host '    .\scripts\setup-ffmpeg.ps1' -ForegroundColor White
    exit 1
}

Write-Host '[1/7] Verifica FFmpeg 8.1 LGPL (5/5 DLL presenti): OK' -ForegroundColor Green

# 3. Pulizia cartella publish + dotnet publish Release self-contained win-x64
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
New-Item -ItemType Directory -Path $ReleaseDir -Force | Out-Null
if (Test-Path $PublishDir) {
    Remove-Item -Path $PublishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

Write-Host '[2/7] Pubblicazione Release self-contained (win-x64)...' -ForegroundColor Cyan
& dotnet publish $AppCsproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $PublishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish fallito con exit code $LASTEXITCODE."
}

# 4. Copia native/ffmpeg/*.dll e i soli asset brand usati a runtime nella cartella pubblicata + verifica file essenziali
Write-Host '[3/7] Copia runtime FFmpeg e asset brand essenziali...' -ForegroundColor Cyan

$publishFfmpegDir = Join-Path $PublishDir 'native\ffmpeg'
New-Item -ItemType Directory -Path $publishFfmpegDir -Force | Out-Null
Copy-Item -Path (Join-Path $FfmpegSourceDir '*.dll') -Destination $publishFfmpegDir -Force

$publishBrandingDir = Join-Path $PublishDir 'assets\branding'
New-Item -ItemType Directory -Path $publishBrandingDir -Force | Out-Null
foreach ($asset in $RequiredBrandingFiles) {
    $sourceAssetPath = Join-Path $BrandingSourceDir $asset
    if (-not (Test-Path $sourceAssetPath)) {
        throw "Asset brand essenziale mancante in assets/branding/: $asset"
    }
    Copy-Item -Path $sourceAssetPath -Destination (Join-Path $publishBrandingDir $asset) -Force
}

# Verifica integrità dei file essenziali nella cartella pubblicata
$essentialFiles = @(
    (Join-Path $PublishDir 'KHvision.App.exe')
)
foreach ($dll in $RequiredFfmpegDlls) {
    $essentialFiles += (Join-Path $publishFfmpegDir $dll)
}
foreach ($asset in $RequiredBrandingFiles) {
    $essentialFiles += (Join-Path $publishBrandingDir $asset)
}

foreach ($filePath in $essentialFiles) {
    if (-not (Test-Path $filePath)) {
        throw "Verifica pacchetto fallita: file essenziale mancante -> $filePath"
    }
}

Write-Host '[4/7] Verifica file essenziali in dist/publish/win-x64/: OK' -ForegroundColor Green

# 5. Generazione archivio portabile ZIP in dist/<version>/
$ZipPath = Join-Path $ReleaseDir "KHvision-$Version-portable-win-x64.zip"
if (Test-Path $ZipPath) {
    Remove-Item -Path $ZipPath -Force
}

Write-Host "[5/7] Creazione archivio portabile: $(Split-Path $ZipPath -Leaf)..." -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $PublishDir,
    $ZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)

if (-not (Test-Path $ZipPath)) {
    throw "Generazione archivio ZIP fallita: $ZipPath"
}

$zipSizeMb = [math]::Round((Get-Item $ZipPath).Length / 1MB, 2)
Write-Host "      Archivio portabile pronto: $ZipPath ($zipSizeMb MB)" -ForegroundColor Green

# 6. Ricerca automatica ISCC.exe (Inno Setup 6) e compilazione installer .exe
function Find-InnoSetupCompiler {
    $candidates = @()

    if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
        $candidates += (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $candidates += (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LocalAppData)) {
        $candidates += (Join-Path $env:LocalAppData 'Programs\Inno Setup 6\ISCC.exe')
    }

    foreach ($candidate in $candidates) {
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    $inPath = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($inPath -and -not [string]::IsNullOrWhiteSpace($inPath.Source)) {
        return $inPath.Source
    }

    return $null
}

$GeneratedArtifacts = [System.Collections.Generic.List[string]]::new()
$GeneratedArtifacts.Add($ZipPath)

$SetupExePath = $null
$IsccPath = Find-InnoSetupCompiler
if ($null -ne $IsccPath) {
    if (-not (Test-Path $IssPath)) {
        throw "Script Inno Setup non trovato: $IssPath"
    }

    Write-Host "[6/7] Compilazione installer Windows con Inno Setup 6 ($IsccPath)..." -ForegroundColor Cyan
    & $IsccPath "/DAppVersion=$Version" "/DAppNumericVersion=$NumericVersion" "/DOutputDir=$ReleaseDir" $IssPath
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC.exe fallito con exit code $LASTEXITCODE."
    }

    $SetupExePath = Join-Path $ReleaseDir "KHvision-Setup-$Version-win-x64.exe"
    if (-not (Test-Path $SetupExePath)) {
        throw "Installer compilato non trovato nel percorso atteso: $SetupExePath"
    }

    $GeneratedArtifacts.Add($SetupExePath)
}
else {
    Write-Host ''
    Write-Host '[6/7] Inno Setup 6 (ISCC.exe) non trovato su questo PC.' -ForegroundColor Yellow
    Write-Host "      La build portabile ZIP e stata completata con successo: $ZipPath ($zipSizeMb MB)" -ForegroundColor Green
    Write-Host ''
    Write-Host '      Per abilitare la generazione automatica del file KHvision-Setup.exe, installa Inno Setup 6:' -ForegroundColor Yellow
    Write-Host '          winget install JRSoftware.InnoSetup' -ForegroundColor White
    Write-Host '      e riesegui:' -ForegroundColor Yellow
    Write-Host '          .\scripts\build-installer.ps1' -ForegroundColor White
}

# 7. Generazione SHA256SUMS.txt in dist/<version>/
Write-Host '[7/7] Generazione checksum SHA-256 (SHA256SUMS.txt)...' -ForegroundColor Cyan
$ChecksumPath = Join-Path $ReleaseDir 'SHA256SUMS.txt'
$checksumLines = [System.Collections.Generic.List[string]]::new()
foreach ($artifactPath in $GeneratedArtifacts) {
    $hash = (Get-FileHash -Path $artifactPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $fileName = Split-Path $artifactPath -Leaf
    $checksumLines.Add("$hash  $fileName")
}
[System.IO.File]::WriteAllLines($ChecksumPath, $checksumLines, [System.Text.UTF8Encoding]::new($false))

Write-Host ''
Write-Host '============================================================' -ForegroundColor Green
Write-Host " BUILD PACKAGING COMPLETATA CON SUCCESSO (dist/$Version/)" -ForegroundColor Green
Write-Host " - Portable ZIP : $ZipPath ($zipSizeMb MB)" -ForegroundColor White
if ($null -ne $SetupExePath) {
    $exeSizeMb = [math]::Round((Get-Item $SetupExePath).Length / 1MB, 2)
    Write-Host " - Setup EXE    : $SetupExePath ($exeSizeMb MB)" -ForegroundColor White
}
Write-Host " - Checksums    : $ChecksumPath" -ForegroundColor White
Write-Host '============================================================' -ForegroundColor Green
