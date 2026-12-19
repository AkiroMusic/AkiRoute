# Pester tests for the committed asset manifest: the pinned archive identity is
# part of the release contract and must not drift silently.
BeforeAll {
    $script:manifestPath = Join-Path $PSScriptRoot '..\assets\xray-manifest.json'
}

Describe 'Xray asset manifest' {
    BeforeAll {
        $script:manifest = Get-Content -LiteralPath $script:manifestPath -Raw | ConvertFrom-Json
    }

    It 'pins a concrete version, not latest' {
        $script:manifest.version | Should -Match '^v\d+\.\d+\.\d+$'
        $script:manifest.url | Should -Not -BeLike '*releases/latest*'
        $script:manifest.url | Should -BeLike "*download/$($script:manifest.version)/*"
    }

    It 'pins the expected windows-x64 archive SHA-256' {
        $script:manifest.sha256.ToLowerInvariant() |
            Should -Be 'd004c39288ce9ada487c6f398c7c545f7d749e44bdfdd59dbc9f865afba4e1ad'
    }

    It 'lists every required runtime asset' {
        $required = @($script:manifest.required)
        $required | Should -Contain 'xray.exe'
        $required | Should -Contain 'geoip.dat'
        $required | Should -Contain 'geosite.dat'
        # TUN is not implemented; the unused Wintun driver is not shipped.
        $required | Should -Not -Contain 'wintun.dll'
    }

    It 'declares the platform and architecture it was verified on' {
        $script:manifest.platform | Should -Be 'windows'
        $script:manifest.arch | Should -Be 'amd64'
    }
}
