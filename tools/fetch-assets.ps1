# Downloads the pinned xray-core assets into Akiroute/Assets from the committed
# manifest (tools/assets/xray-manifest.json). The archive is verified against
# BOTH the manifest SHA-256 and the official release digest sidecar; extraction
# happens in a fresh staging directory and the asset set is installed only after
# every required entry validated. A failed install restores the previous files.
param(
    [string]$ManifestPath = (Join-Path $PSScriptRoot 'assets\xray-manifest.json'),
    [string]$CacheDir = (Join-Path $PSScriptRoot 'cache')
)

$ErrorActionPreference = 'Stop'

$root    = Split-Path -Parent $PSScriptRoot
$engine  = Join-Path $root 'Akiroute\Assets\engine'
$rules   = Join-Path $root 'Akiroute\Assets\rules'

if (-not (Test-Path -LiteralPath $ManifestPath)) {
    throw "Asset manifest not found: $ManifestPath"
}

$manifest = Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json
foreach ($field in 'version', 'url', 'sha256', 'required') {
    if (-not $manifest.PSObject.Properties[$field]) {
        throw "Manifest is missing required field '$field'."
    }
}

if ($manifest.sha256 -notmatch '^[0-9a-fA-F]{64}$') {
    throw "Manifest sha256 is not a 64-character hex digest."
}

$version = [string]$manifest.version
$zipName = "xray-$version-win64.zip"
New-Item -ItemType Directory -Force -Path $CacheDir, $engine, $rules | Out-Null
$zip = Join-Path $CacheDir $zipName

if (-not (Test-Path -LiteralPath $zip) -or (Get-Item -LiteralPath $zip).Length -lt 1000000) {
    Write-Host "Downloading $($manifest.url) ..."
    Invoke-WebRequest -Uri $manifest.url -OutFile $zip -UseBasicParsing -TimeoutSec 300
} else {
    Write-Host "Using cached archive: $zip"
}

$actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $manifest.sha256.ToLowerInvariant()) {
    Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
    throw "Archive SHA-256 $actual does not match the manifest ($($manifest.sha256)). The download was deleted."
}

# Cross-check the official sidecar as well; keeps corruption/tampering detection
# independent from the locally committed manifest.
$dgst = Join-Path $CacheDir "$zipName.dgst"
$sidecarUrl = $manifest.url + '.dgst'
if ($manifest.url -notlike '*.zip') {
    $sidecarUrl = $manifest.url + '.dgst'
}
Write-Host 'Downloading the official digest sidecar for cross-checking ...'
Invoke-WebRequest -Uri $sidecarUrl -OutFile $dgst -UseBasicParsing -TimeoutSec 120
& (Join-Path $PSScriptRoot 'Verify-XrayDigest.ps1') -ZipPath $zip -DigestPath $dgst

$staging = Join-Path $PSScriptRoot ("xray-staging-" + [guid]::NewGuid().ToString('N'))
try {
    Write-Host 'Extracting into a fresh staging directory ...'
    Expand-Archive -LiteralPath $zip -DestinationPath $staging -Force

    $missing = @()
    foreach ($name in $manifest.required) {
        if (-not (Test-Path -LiteralPath (Join-Path $staging $name))) {
            $missing += $name
        }
    }
    if ($missing.Count -gt 0) {
        throw ("Required asset(s) missing from the archive: " + ($missing -join ', '))
    }

    # Install with per-file backups; a partial failure restores everything.
    $map = @{
        'xray.exe'    = $engine
        'geoip.dat'   = $rules
        'geosite.dat' = $rules
    }

    $backups = @()
    $installed = @()
    try {
        foreach ($name in $manifest.required) {
            if (-not $map.ContainsKey($name)) {
                continue
            }
            $source = Join-Path $staging $name
            $target = Join-Path $map[$name] $name
            $backup = $target + '.bak-' + [guid]::NewGuid().ToString('N')
            if (Test-Path -LiteralPath $target) {
                Copy-Item -LiteralPath $target -Destination $backup -Force
                $backups += @{ Target = $target; Backup = $backup }
            }
            Copy-Item -LiteralPath $source -Destination $target -Force
            $installed += $target
            Write-Host ("OK  {0}  {1} bytes" -f $target, (Get-Item -LiteralPath $target).Length)
        }
    }
    catch {
        foreach ($entry in $backups) {
            if (Test-Path -LiteralPath $entry.Backup) {
                Copy-Item -LiteralPath $entry.Backup -Destination $entry.Target -Force
            }
        }
        foreach ($file in $installed) {
            if (-not ($backups | Where-Object { $_.Target -eq $file })) {
                Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
            }
        }
        throw
    }
    finally {
        foreach ($entry in $backups) {
            Remove-Item -LiteralPath $entry.Backup -Force -ErrorAction SilentlyContinue
        }
    }
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host 'Done.'
