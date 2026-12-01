param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA "OpenVJ\models")
)

$ErrorActionPreference = "Stop"
$manifestPath = Join-Path (Split-Path -Parent $PSScriptRoot) "models\models.manifest.json"
if (!(Test-Path $manifestPath)) {
    throw "Model manifest not found: $manifestPath"
}

$manifest = Get-Content -Raw -Path $manifestPath | ConvertFrom-Json
$spec = $manifest.mask
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$targetPath = Join-Path $Destination $spec.file

Write-Host "[OpenVJ] Model : $($spec.id) ($($spec.file))"
Write-Host "[OpenVJ] License: $($spec.license) — PeterL1n/RobustVideoMatting weights are licensed under GPL-3.0."
Write-Host "[OpenVJ] Target : $targetPath"

$needsDownload = $true
if (Test-Path $targetPath) {
    $existingSize = (Get-Item $targetPath).Length
    $existingHash = (Get-FileHash -Algorithm SHA256 -Path $targetPath).Hash.ToLowerInvariant()
    if ($existingSize -eq [long]$spec.byteSize -and $existingHash -eq $spec.sha256.ToLowerInvariant()) {
        Write-Host "[OpenVJ] Cached model already verified (SHA-256 match)."
        $needsDownload = $false
    }
    else {
        Write-Warning "[OpenVJ] Cached model checksum/size mismatch; re-downloading..."
    }
}

if ($needsDownload) {
    $tempPath = "$targetPath.download"
    try {
        Invoke-WebRequest -Uri $spec.sourceUrl -OutFile $tempPath -UseBasicParsing
        $actualSize = (Get-Item $tempPath).Length
        $actualHash = (Get-FileHash -Algorithm SHA256 -Path $tempPath).Hash.ToLowerInvariant()
        if ($actualSize -ne [long]$spec.byteSize -or $actualHash -ne $spec.sha256.ToLowerInvariant()) {
            throw "Verification failed for $($spec.file): expected size=$($spec.byteSize) sha256=$($spec.sha256), got size=$actualSize sha256=$actualHash"
        }
        Move-Item -Force -Path $tempPath -Destination $targetPath
        Write-Host "[OpenVJ] Downloaded and verified $($spec.file) ($actualSize bytes, SHA-256=$actualHash)."
    }
    finally {
        if (Test-Path $tempPath) {
            Remove-Item -Force -Path $tempPath
        }
    }
}
