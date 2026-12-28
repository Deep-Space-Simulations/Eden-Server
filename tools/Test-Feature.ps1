[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$Filter,
    [switch]$Focused
)

$ErrorActionPreference = 'Stop'

function Get-FocusedTestSources([string]$Root, [string]$ClassName) {
    # Index top-level declarations, including every part of partial classes.
    # Textual references can miss dependencies. Retry a failed build with the full project.
    $sources = @{}
    $types = @{}
    $pending = [Collections.Generic.Queue[string]]::new()
    $declaration = [regex]'(?m)^(?:public|internal) (?:\w+ )*?(?:class|struct|interface|record|enum) (\w+)'
    foreach ($file in [IO.Directory]::EnumerateFiles($Root, '*.cs', [IO.SearchOption]::AllDirectories)) {
        $path = [IO.Path]::GetRelativePath($Root, $file)
        if ($path -match '^(bin|obj)[\\/]') { continue }
        $code = [IO.File]::ReadAllText($file)
        $sources[$path] = $code
        foreach ($match in $declaration.Matches($code)) {
            $types[$match.Groups[1].Value] += @($path)
        }
        # Shared fixtures include extension methods that callers reference without a type name.
        if ($path -match '^Fixtures[\\/]' -or $code -match '(?m)^(global using |\[assembly:)') {
            $pending.Enqueue($path)
        }
    }

    if (!$types.ContainsKey($ClassName)) { return }
    foreach ($path in $types[$ClassName]) { $pending.Enqueue($path) }
    $included = [Collections.Generic.HashSet[string]]::new()
    while ($pending.Count) {
        $path = $pending.Dequeue()
        if (!$included.Add($path)) { continue }
        foreach ($word in [regex]::Matches($sources[$path], '\b[A-Z]\w+')) {
            if (!$types.ContainsKey($word.Value)) { continue }
            foreach ($dependency in $types[$word.Value]) { $pending.Enqueue($dependency) }
            $types.Remove($word.Value)
        }
    }
    $included | Sort-Object
}

if ([string]::IsNullOrWhiteSpace($Filter)) {
    throw 'Supply a test filter selecting the affected methods or classes.'
}
$repositoryRoot = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $repositoryRoot
try {
    $project = 'tests/Eden.Protocol.Tests/Eden.Protocol.Tests.csproj'
    $output = 'artifacts/feature-tests'
    $results = Join-Path $output ('results/' + [Guid]::NewGuid().ToString('N'))
    Write-Host "Filter: $Filter"
    $buildTimer = [Diagnostics.Stopwatch]::StartNew()
    $options = @()
    if ($Focused) {
        if ($Filter -notmatch '^FullyQualifiedName=Eden\.Protocol\.Tests\.(?:\w+\.)*(\w+)\.\w+$') {
            throw 'Use -Focused with one exact FullyQualifiedName=... method filter.'
        }
        $sources = @(Get-FocusedTestSources (Split-Path (Join-Path $repositoryRoot $project)) $Matches[1])
        if ($sources.Count) {
            $list = Join-Path $repositoryRoot "$results/sources.txt"
            [IO.Directory]::CreateDirectory((Split-Path $list)) | Out-Null
            [IO.File]::WriteAllText($list, ($sources -join ';'))
            $options = @("-p:EdenTestSources=$list")
            Write-Host "Focused build with $($sources.Count) test source files."
        }
        else {
            Write-Warning 'Test class not found in the source index. Building the full test project.'
        }
    }
    if ($options.Count) {
        & dotnet build $project --artifacts-path $output --verbosity quiet @options *> "$results/focused-build.log"
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Focused build failed. See $results/focused-build.log. Retrying with all test sources."
            $options = @()
        }
    }
    if (!$options.Count) {
        & dotnet build $project --artifacts-path $output --verbosity quiet
    }
    if ($LASTEXITCODE -ne 0) {
        throw 'Feature build failed.'
    }
    $buildTimer.Stop()
    $testTimer = [Diagnostics.Stopwatch]::StartNew()
    & dotnet test $project --artifacts-path $output --no-build @options --filter $Filter `
        --logger 'trx;LogFileName=tests.trx' --results-directory $results
    $testExitCode = $LASTEXITCODE
    $testTimer.Stop()
    $report = Join-Path $results 'tests.trx'
    if (-not (Test-Path -LiteralPath $report)) {
        throw 'The test runner produced no result report.'
    }
    [xml]$trx = Get-Content -LiteralPath $report -Raw
    $count = [int]$trx.TestRun.ResultSummary.Counters.total
    Write-Host ('Matched {0} tests. Build {1:N2}s. Tests {2:N2}s.' -f `
        $count, $buildTimer.Elapsed.TotalSeconds, $testTimer.Elapsed.TotalSeconds)
    if ($count -eq 0) {
        throw "No tests matched filter '$Filter'."
    }
    if ($testExitCode -ne 0) {
        throw "Feature tests failed. See $report."
    }
}
finally {
    Pop-Location
}
