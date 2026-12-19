# Builds the release package from committed source: self-contained .NET +
# WinAppSDK, pinned engine assets, notices, version/source manifest, ZIP + SHA256.
# Run from a clean committed tree. -AllowDirtyForLocalVerification exists only
# for pre-commit verification and records the dirty state in the manifest.
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [string]$OutputRoot,

    [switch]$AllowDirtyForLocalVerification
)

$ErrorActionPreference = 'Stop'
$scriptRoot = $PSScriptRoot
if (-not $scriptRoot) {
    $scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$repo = Split-Path -Parent $scriptRoot
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $repo 'release'
}

$dirty = (& git -C $repo status --porcelain | Out-String).Trim()
if ($dirty -and -not $AllowDirtyForLocalVerification) {
    throw "Working tree is not clean; commit the release source before packaging."
}

$commit = (& git -C $repo rev-parse HEAD).Trim()
$sdk = (& dotnet --version).Trim()

$staging = Join-Path $OutputRoot ("staging-" + [guid]::NewGuid().ToString('N'))
$appDir = Join-Path $staging "Akiroute-$Version-win-x64"
New-Item -ItemType Directory -Force -Path $appDir | Out-Null

try {
    Write-Host "Publishing self-contained win-x64 build ..."
    & dotnet publish (Join-Path $repo 'Akiroute\Akiroute.csproj') `
        -c Release -r win-x64 --self-contained true -p:Platform=x64 `
        -o $appDir --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $required = @(
        'Akiroute.exe',
        'Akiroute.dll',
        'Akiroute.pri',
        'coreclr.dll',
        'hostfxr.dll',
        'hostpolicy.dll',
        'Assets\engine\xray.exe',
        'Assets\rules\geoip.dat',
        'Assets\rules\geosite.dat'
    )
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $appDir $relative))) {
            throw "Package is missing required file: $relative"
        }
    }

    $exeVersion = (Get-Item -LiteralPath (Join-Path $appDir 'Akiroute.exe')).VersionInfo.FileVersion
    if (-not $exeVersion.StartsWith($Version, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Assembly version $exeVersion does not match requested package version $Version."
    }

    Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $appDir -Force
    Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination $appDir -Force

    $engine = Join-Path $appDir 'Assets\engine\xray.exe'
    $engineVersion = (& $engine version 2>&1 | Select-Object -First 1)
    $engineHash = (Get-FileHash -LiteralPath $engine -Algorithm SHA256).Hash.ToLowerInvariant()

    $payload = Get-ChildItem -LiteralPath $appDir -File -Recurse |
        Sort-Object FullName |
        ForEach-Object {
            [pscustomobject]@{
                path = $_.FullName.Substring($appDir.Length + 1).Replace('\', '/')
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                bytes = $_.Length
            }
        }

    $manifest = [ordered]@{
        product = 'AkiRoute'
        version = $Version
        commit = $commit
        treeDirty = [bool]$dirty
        sdk = $sdk
        runtime = 'Microsoft.NETCore.App / Microsoft.WindowsDesktop.App (self-contained)'
        engine = [ordered]@{ version = [string]$engineVersion; sha256 = $engineHash }
        packagedAtUtc = (Get-Date).ToUniversalTime().ToString('o')
        payload = $payload
    }
    $manifest | ConvertTo-Json -Depth 6 |
        Set-Content -LiteralPath (Join-Path $appDir 'manifest.json') -Encoding utf8

    $zip = Join-Path $OutputRoot "Akiroute-$Version-win-x64.zip"
    if (Test-Path -LiteralPath $zip) {
        Remove-Item -LiteralPath $zip -Force
    }
    Compress-Archive -Path $appDir -DestinationPath $zip -CompressionLevel Optimal
    $zipHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$zipHash  $(Split-Path -Leaf $zip)" |
        Set-Content -LiteralPath ($zip + '.sha256') -Encoding ascii

    Write-Host "Package: $zip"
    Write-Host "SHA256:  $zipHash"
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}
