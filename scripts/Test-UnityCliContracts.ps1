param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [string]$DotNetPath = 'dotnet',
    [string]$OutputDirectory = 'artifacts/cli-contract-tests'
)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
$outputRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot $OutputDirectory))
$appRoot = [IO.Path]::GetFullPath($AppDirectory)
if (-not (Test-Path -LiteralPath (Join-Path $appRoot 'FluenityHub.dll'))) { throw 'Build FluenityHub before running the CLI contracts.' }
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
& $DotNetPath build (Join-Path $repositoryRoot 'tests/UnityCliContractTests/FixtureCli/FixtureCli.csproj') -c Release -o (Join-Path $outputRoot 'fixture') -v minimal
if ($LASTEXITCODE -ne 0) { throw 'CLI fixture build failed.' }
& $DotNetPath build (Join-Path $repositoryRoot 'tests/UnityCliContractTests/UnityCliContractTests.csproj') -c Release -o (Join-Path $outputRoot 'runner') -v minimal
if ($LASTEXITCODE -ne 0) { throw 'CLI contract test build failed.' }
& $DotNetPath (Join-Path $outputRoot 'runner/UnityCliContractTests.dll') $appRoot (Join-Path $outputRoot 'fixture/FixtureCli.exe') (Join-Path $outputRoot 'results')
if ($LASTEXITCODE -ne 0) { throw 'CLI contract tests failed.' }
