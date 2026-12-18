<#
.SYNOPSIS
    Scarica ed estrae le DLL runtime LGPL di FFmpeg 8.1 (64-bit Windows) per KHvision.

.DESCRIPTION
    Allineato esattamente a FFmpeg.AutoGen 8.1.0 (major ABI: avcodec-62, avformat-62,
    avutil-60, swscale-9, swresample-6).
    Risolve l'asset ufficiale shared LGPL tramite GitHub API di BtbN/FFmpeg-Builds
    (con fallback su URL diretto) oppure estrae offline da uno zip locale (-LocalZip).
#>

[CmdletBinding()]
param(
    [string]$LocalZip,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
$TargetDir = Join-Path $RepoRoot 'native\ffmpeg'
$AssetName = 'ffmpeg-n8.1-latest-win64-lgpl-shared-8.1.zip'
$ApiUrl = 'https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/tags/latest'
$FallbackDownloadUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/$AssetName"

$RequiredDlls = @(
    'avcodec-62.dll',
    'avformat-62.dll',
    'avutil-60.dll',
    'swscale-9.dll',
    'swresample-6.dll'
)

New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

# Controlla se tutte e 5 le DLL FFmpeg 8.1 sono già presenti
$allPresent = $true
foreach ($dll in $RequiredDlls) {
    if (-not (Test-Path (Join-Path $TargetDir $dll))) {
        $allPresent = $false
        break
    }
}

if ($allPresent -and -not $Force -and [string]::IsNullOrWhiteSpace($LocalZip)) {
    Write-Host '[KHvision] Tutte e 5 le DLL FFmpeg 8.1 LGPL sono gia presenti in native/ffmpeg/.' -ForegroundColor Green
    Get-ChildItem -Path $TargetDir -Filter '*.dll' | Sort-Object Name | Format-Table Name, @{Name='SizeMB';Expression={[math]::Round($_.Length / 1MB, 2)}} -AutoSize
    Write-Host 'Usa -Force per riscaricare o -LocalZip <percorso> per estrarre da archivio locale.' -ForegroundColor DarkGray
    exit 0
}

$TempZip = Join-Path $env:TEMP "khvision-ffmpeg-8.1-lgpl-$([Guid]::NewGuid().ToString('N')).zip"
$TempExtract = Join-Path $env:TEMP "khvision-ffmpeg-extract-$([Guid]::NewGuid().ToString('N'))"
$ZipToExtract = $null
$DeleteZipAfter = $false

try {
    if (-not [string]::IsNullOrWhiteSpace($LocalZip)) {
        if (-not (Test-Path $LocalZip)) {
            throw "Archivio locale non trovato: $LocalZip"
        }

        $ZipToExtract = (Resolve-Path $LocalZip).Path
        Write-Host "[KHvision] Utilizzo archivio locale: $ZipToExtract" -ForegroundColor Cyan
    }
    else {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $DownloadUrl = $FallbackDownloadUrl

        Write-Host '[KHvision] Risoluzione release FFmpeg 8.1 LGPL tramite GitHub API...' -ForegroundColor Cyan
        try {
            $headers = @{ 'User-Agent' = 'KHvision-FFmpeg-Setup/1.0' }
            $release = Invoke-RestMethod -Uri $ApiUrl -Headers $headers -UseBasicParsing
            $asset = $release.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
            if ($asset -and $asset.browser_download_url) {
                $DownloadUrl = $asset.browser_download_url
                Write-Host "           Asset trovato via API: $($asset.name)" -ForegroundColor DarkGray
            }
            else {
                Write-Host "           Asset esatto non trovato nell'elenco API, uso URL diretto di fallback." -ForegroundColor Yellow
            }
        }
        catch {
            Write-Host "           GitHub API non raggiungibile ($($_.Exception.Message)), uso URL diretto di fallback." -ForegroundColor Yellow
        }

        Write-Host '[KHvision] Download FFmpeg 8.1 LGPL Shared (win64)...' -ForegroundColor Cyan
        Write-Host "           URL: $DownloadUrl" -ForegroundColor DarkGray
        Invoke-WebRequest -Uri $DownloadUrl -OutFile $TempZip -Headers @{ 'User-Agent' = 'KHvision-FFmpeg-Setup/1.0' } -UseBasicParsing

        $ZipToExtract = $TempZip
        $DeleteZipAfter = $true
    }

    Write-Host '[KHvision] Estrazione DLL runtime FFmpeg 8.1 in native/ffmpeg/...' -ForegroundColor Cyan
    Expand-Archive -Path $ZipToExtract -DestinationPath $TempExtract -Force

    # Rimuove eventuali vecchie DLL (es. versioni 7.x) prima della copia
    Get-ChildItem -Path $TargetDir -Filter '*.dll' -ErrorAction SilentlyContinue | Remove-Item -Force

    $copied = @()
    foreach ($dll in $RequiredDlls) {
        $found = Get-ChildItem -Path $TempExtract -Recurse -Filter $dll | Select-Object -First 1
        if (-not $found) {
            throw "DLL richiesta per FFmpeg 8.1 ABI non trovata nell'archivio: $dll"
        }

        $destPath = Join-Path $TargetDir $dll
        Copy-Item -Path $found.FullName -Destination $destPath -Force
        $copied += (Get-Item $destPath)
    }

    # Verifica esplicita finale di tutte e 5 le DLL attese
    foreach ($dll in $RequiredDlls) {
        if (-not (Test-Path (Join-Path $TargetDir $dll))) {
            throw "Verifica fallita: manca $dll in $TargetDir"
        }
    }

    Write-Host ''
    Write-Host '[KHvision] Installazione FFmpeg 8.1 LGPL completata e verificata (5/5 DLL):' -ForegroundColor Green
    $copied | Sort-Object Name | Format-Table Name, @{Name='SizeMB';Expression={[math]::Round($_.Length / 1MB, 2)}} -AutoSize
    Write-Host "Percorso: $TargetDir" -ForegroundColor DarkGray
}
finally {
    if ($DeleteZipAfter -and (Test-Path $TempZip)) {
        Remove-Item -Path $TempZip -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $TempExtract) {
        Remove-Item -Path $TempExtract -Recurse -Force -ErrorAction SilentlyContinue
    }
}
