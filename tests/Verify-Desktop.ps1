[CmdletBinding()]
param([switch] $SkipBuild)

# Windows / .NET Framework 4.8. Explicitly select only isolated test families.
$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    if (-not $SkipBuild) {
        dotnet build EverDefault.slnx -c Release -v minimal
        if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
    }

    $families = @(
        'JsonRuleStoreTests',
        'JsonBaselineStoreTests',
        'JsonChangeLogStoreTests',
        'JsonSettingsStoreTests',
        'SerializationContractTests',
        'RuleCatalogImmutabilityTests',
        'ServiceExecutionTests',
        'ServicePreferenceTests',
        'ServiceSchedulingTests',
        'ServiceRuleChangeTests',
        'ServiceWatchDispatchTests',
        'ServiceWatchManagerTests',
        'ServiceObservationTests',
        'ServiceUserScopeTests',
        'RuleConflictDetectorTests',
        'DefaultAppConflictsTests',
        'PipeFramingTests',
        'WildcardTests',
        'RegPathTests',
        'RegistryDataConverterTests',
        'AppFormatsTests',
        'UserPathExpanderTests',
        'NameSpaceClassifierTests',
        'RuleBackupReaderTests',
        'DefaultAppRuleGrouperTests',
        'Desktop',
        'EditorFlow',
        'StorageReliability',
        'Polling',
        'Notification',
        'UpdateCheck'
    )
    $filter = ($families | ForEach-Object { "FullyQualifiedName~EverDefault.Tests.$_" }) -join '|'
    $results = 'tests/EverDefault.Tests/bin/Release/desktop-checks'
    $file = "results-$([guid]::NewGuid().ToString('N')).trx"
    dotnet test tests/EverDefault.Tests -c Release --no-build --filter $filter --results-directory $results --logger "trx;LogFileName=$file" --logger "console;verbosity=minimal"
    if ($LASTEXITCODE -ne 0) { throw 'Desktop regression tests failed.' }
    [xml]$report = Get-Content -LiteralPath (Join-Path $results $file) -Raw -Encoding UTF8
    $counters = $report.TestRun.ResultSummary.Counters
    if ([int]$counters.total -eq 0 -or [int]$counters.passed -ne [int]$counters.total) {
        throw 'The selected tests were not all executed successfully.'
    }
    $classes = $report.TestRun.TestDefinitions.UnitTest.TestMethod.className
    foreach ($family in $families) {
        if (-not ($classes -like "EverDefault.Tests.$family*")) {
            throw "Missing test family $family"
        }
    }

    dotnet run --project tests/EverDefault.DesktopSmoke -c Release
    if ($LASTEXITCODE -ne 0) { throw 'WPF control checks failed.' }
}
finally {
    Pop-Location
}
