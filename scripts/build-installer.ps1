<#
.SYNOPSIS
    Compila il pacchetto Release portabile (.zip) e l'installer Windows (.exe tramite Inno Setup 6) per KHvision.

.DESCRIPTION
    1. Legge <Version> automaticamente da Directory.Build.props (senza mai modificarlo) e ricava la versione numerica Windows X.Y.Z.W.
    2. Verifica la presenza delle 5 DLL FFmpeg 8.1 LGPL in native/ffmpeg/.
    3. Esegue dotnet publish self-contained win-x64 di KHvision.App in dist/publish/win-x64/ (staging pulito).
    4. Pubblica KHvision.CaptionsWorker self-contained win-x64 in dist/publish/win-x64/captions-worker/ mantenendo
       solo i runtime Windows x64 (CPU + Vulkan, senza Linux/macOS/ARM/x86/CUDA/Metal).
    5. Copia native/ffmpeg/*.dll e i soli asset brand usati a runtime in dist/publish/win-x64/ verificando tutti i file essenziali.
    6. Genera sempre lo zip portabile dist/<version>/KHvision-<version>-portable-win-x64.zip.
    7. Cerca automaticamente ISCC.exe (Inno Setup 6): se presente compila installer/KHvision.iss generando
       dist/<version>/KHvision-Setup-<version>-win-x64.exe; altrimenti completa la build portabile e mostra il comando winget.
    8. Genera dist/<version>/SHA256SUMS.txt con gli hash SHA-256 di tutti gli artefatti creati.
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$PropsPath = Join-Path $RepoRoot 'Directory.Build.props'
$AppCsproj = Join-Path $RepoRoot 'src\KHvision.App\KHvision.App.csproj'
$CaptionsWorkerCsproj = Join-Path $RepoRoot 'src\KHvision.CaptionsWorker\KHvision.CaptionsWorker.csproj'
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

$RequiredCaptionsWorkerFiles = @(
    'KHvision.CaptionsWorker.exe',
    'KHvision.CaptionsWorker.dll',
    'KHvision.CaptionsWorker.deps.json',
    'KHvision.CaptionsWorker.runtimeconfig.json',
    'Whisper.net.dll',
    'runtimes\win-x64\ggml-base-whisper.dll',
    'runtimes\win-x64\ggml-cpu-whisper.dll',
    'runtimes\win-x64\ggml-whisper.dll',
    'runtimes\win-x64\whisper.dll',
    'runtimes\vulkan\win-x64\ggml-base-whisper.dll',
    'runtimes\vulkan\win-x64\ggml-cpu-whisper.dll',
    'runtimes\vulkan\win-x64\ggml-vulkan-whisper.dll',
    'runtimes\vulkan\win-x64\ggml-whisper.dll',
    'runtimes\vulkan\win-x64\whisper.dll'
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

Write-Host '[1/8] Verifica FFmpeg 8.1 LGPL (5/5 DLL presenti): OK' -ForegroundColor Green

# 3. Pulizia cartella publish + dotnet publish Release self-contained win-x64
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
New-Item -ItemType Directory -Path $ReleaseDir -Force | Out-Null
if (Test-Path $PublishDir) {
    Remove-Item -Path $PublishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null

Write-Host '[2/8] Pubblicazione KHvision.App Release self-contained (win-x64)...' -ForegroundColor Cyan
& dotnet publish $AppCsproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $PublishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish (KHvision.App) fallito con exit code $LASTEXITCODE."
}

# 4. Pubblicazione pulita captions-worker self-contained win-x64 (solo runtime Windows x64 CPU + Vulkan)
Write-Host '[3/8] Pubblicazione captions-worker self-contained (win-x64 CPU + Vulkan)...' -ForegroundColor Cyan
$publishWorkerDir = Join-Path $PublishDir 'captions-worker'
if (Test-Path $publishWorkerDir) {
    Remove-Item -Path $publishWorkerDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishWorkerDir -Force | Out-Null

& dotnet publish $CaptionsWorkerCsproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishWorkerDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish (KHvision.CaptionsWorker) fallito con exit code $LASTEXITCODE."
}

# Rimozione rigorosa di file non-Windows x64 (Linux, macOS, ARM, x86, CUDA, Metal, header/PDB)
$workerKernelsDir = Join-Path $publishWorkerDir 'kernels'
if (Test-Path $workerKernelsDir) {
    Remove-Item -Path $workerKernelsDir -Recurse -Force
}

Get-ChildItem -Path $publishWorkerDir -File | Where-Object {
    $_.Extension -in @('.pdb', '.h') -or $_.Name -match '^(ggml-common\.h|ggml-metal-impl\.h)$'
} | Remove-Item -Force

$workerRuntimesDir = Join-Path $publishWorkerDir 'runtimes'
if (Test-Path $workerRuntimesDir) {
    Get-ChildItem -Path $workerRuntimesDir -Directory | Where-Object {
        $_.Name -notin @('win-x64', 'vulkan')
    } | Remove-Item -Recurse -Force

    $workerVulkanDir = Join-Path $workerRuntimesDir 'vulkan'
    if (Test-Path $workerVulkanDir) {
        Get-ChildItem -Path $workerVulkanDir -Directory | Where-Object {
            $_.Name -ne 'win-x64'
        } | Remove-Item -Recurse -Force
    }
}

# 5. Copia native/ffmpeg/*.dll e i soli asset brand usati a runtime nella cartella pubblicata + verifica file essenziali
Write-Host '[4/8] Copia runtime FFmpeg e asset brand essenziali...' -ForegroundColor Cyan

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
foreach ($workerRelPath in $RequiredCaptionsWorkerFiles) {
    $essentialFiles += (Join-Path $publishWorkerDir $workerRelPath)
}

foreach ($filePath in $essentialFiles) {
    if (-not (Test-Path $filePath)) {
        throw "Verifica pacchetto fallita: file essenziale mancante -> $filePath"
    }
}

# Verifica assenza runtime non-Windows / CUDA / Metal dentro captions-worker/
$forbiddenWorkerFiles = Get-ChildItem -Path $publishWorkerDir -Recurse -File | Where-Object {
    $rel = $_.FullName.Substring($publishWorkerDir.Length + 1).Replace('\', '/')
    $_.Extension -in @('.so', '.dylib', '.metal', '.h', '.pdb') -or
    $rel -match '(^|/)(linux|osx|macos|win-x86|win-arm64|arm64|cuda|cublas|cudart|kernels)(/|$)' -or
    $_.Name -match '(cuda|cublas|cudart|metal)'
}
if ($forbiddenWorkerFiles) {
    $badList = ($forbiddenWorkerFiles | ForEach-Object { $_.FullName }) -join "`n - "
    throw "Verifica captions-worker fallita: rilevati file non-win-x64 / non consentiti:`n - $badList"
}

Write-Host '[5/8] Verifica file essenziali e captions-worker (win-x64 CPU + Vulkan) in dist/publish/win-x64/: OK' -ForegroundColor Green

# 6. Generazione archivio portabile ZIP in dist/<version>/
$ZipPath = Join-Path $ReleaseDir "KHvision-$Version-portable-win-x64.zip"
if (Test-Path $ZipPath) {
    Remove-Item -Path $ZipPath -Force
}

Write-Host "[6/8] Creazione archivio portabile: $(Split-Path $ZipPath -Leaf)..." -ForegroundColor Cyan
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

    Write-Host "[7/8] Compilazione installer Windows con Inno Setup 6 ($IsccPath)..." -ForegroundColor Cyan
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
    Write-Host '[7/8] Inno Setup 6 (ISCC.exe) non trovato su questo PC.' -ForegroundColor Yellow
    Write-Host "      La build portabile ZIP e stata completata con successo: $ZipPath ($zipSizeMb MB)" -ForegroundColor Green
    Write-Host ''
    Write-Host '      Per abilitare la generazione automatica del file KHvision-Setup.exe, installa Inno Setup 6:' -ForegroundColor Yellow
    Write-Host '          winget install JRSoftware.InnoSetup' -ForegroundColor White
    Write-Host '      e riesegui:' -ForegroundColor Yellow
    Write-Host '          .\scripts\build-installer.ps1' -ForegroundColor White
}

# 8. Generazione SHA256SUMS.txt in dist/<version>/
Write-Host '[8/8] Generazione checksum SHA-256 (SHA256SUMS.txt)...' -ForegroundColor Cyan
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
