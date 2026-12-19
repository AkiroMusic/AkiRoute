# Enforces that the mandatory real-engine validation actually RAN in CI.
# A TRX file where engine tests are missing or marked NotExecuted (Skip) fails
# the job even though `dotnet test` would exit 0.
param(
    [Parameter(Mandatory = $true)]
    [string[]]$TrxPath
)

$ErrorActionPreference = 'Stop'

$enginePassed = 0
$engineSkipped = 0
$engineFailed = 0
$tuicPassed = 0

foreach ($path in $TrxPath) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "TRX file not found: $path"
    }

    [xml]$trx = Get-Content -LiteralPath $path -Raw
    foreach ($result in $trx.SelectNodes('//*[local-name()="UnitTestResult"]')) {
        $name = [string]$result.testName
        $outcome = [string]$result.outcome

        if ($name -like '*ProtocolVariants_PassRealEngineValidation*') {
            switch ($outcome) {
                'Passed' { $enginePassed++ }
                'NotExecuted' { $engineSkipped++ }
                default { $engineFailed++ }
            }
        }

        if ($name -like '*TuicNode_IsRejectedByBuilder*' -and $outcome -eq 'Passed') {
            $tuicPassed++
        }
    }
}

Write-Host "Engine protocol variants: passed=$enginePassed skipped=$engineSkipped failed=$engineFailed"

if ($engineSkipped -gt 0) {
    throw "Engine validation was skipped ($engineSkipped test(s)); the bundled engine asset or CI setup is broken."
}
if ($engineFailed -gt 0) {
    throw "Engine validation failed ($engineFailed test(s))."
}
if ($enginePassed -lt 12) {
    throw "Expected at least 12 executed engine protocol variants, found $enginePassed."
}
if ($tuicPassed -lt 1) {
    throw "The TUIC builder rejection test did not execute."
}

Write-Host 'Engine validation evidence is complete.'
