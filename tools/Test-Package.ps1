# Structural acceptance for a built package: extracts into a fresh directory and
# verifies the self-contained runtime, app resources, engine assets and notices.
param(
    [Parameter(Mandatory = $true)]
    [string]$PackagePath,

    [string]$ExpectedSha256
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $PackagePath)) {
    throw "Package not found: $PackagePath"
}

$actual = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($ExpectedSha256 -and $actual -ne $ExpectedSha256.ToLowerInvariant()) {
    throw "Package SHA256 $actual does not match expected $ExpectedSha256."
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ('akiroute-package-' + [guid]::NewGuid().ToString('N'))
try {
    Expand-Archive -LiteralPath $PackagePath -DestinationPath $temp -Force
    $root = Get-ChildItem -LiteralPath $temp -Directory | Select-Object -First 1
    if (-not $root) {
        throw 'Package has no top-level directory.'
    }

    $required = @(
        'Akiroute.exe',
        'Akiroute.pri',
        'coreclr.dll',
        'hostfxr.dll',
        'hostpolicy.dll',
        'Assets\engine\xray.exe',
        'Assets\rules\geoip.dat',
        'Assets\rules\geosite.dat',
        'LICENSE',
        'THIRD-PARTY-NOTICES.md',
        'manifest.json'
    )
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $root.FullName $relative))) {
            throw "Package is missing: $relative"
        }
    }

    $manifest = Get-Content -LiteralPath (Join-Path $root.FullName 'manifest.json') -Raw | ConvertFrom-Json
    if (-not $manifest.commit -or -not $manifest.engine.sha256) {
        throw 'manifest.json lacks commit or engine identity.'
    }

    $runtimeConfig = Get-Content -LiteralPath (Join-Path $root.FullName 'Akiroute.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($runtimeConfig.runtimeOptions.includedFrameworks) {
        Write-Host 'Self-contained runtime: includedFrameworks present.'
    } else {
        throw 'Akiroute.runtimeconfig.json is framework-dependent (no includedFrameworks).'
    }

    Write-Host "Package OK: $PackagePath (commit $($manifest.commit), engine $($manifest.engine.version))"
}
finally {
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
