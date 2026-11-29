#Requires -Version 7.0
<#
.SYNOPSIS
    Builds samples/NetWasmConsumer with the NetWasm SDK and runs it as a WASI component.

.DESCRIPTION
    NetWasm (https://www.netwasm.com/) compiles the reachable program ahead of time into a WASI 0.3
    WebAssembly component. This gate proves the packed Ahtola ADO.NET provider compiles there and
    that its probe passes inside the component:

    1. restores the sample against the locally packed Devolutions.Ahtola.* packages (or, with
       -UseProjectReferences, against the source tree);
    2. builds it, and fails if the NetWasm compiler reports a reachable API that NetWasm lacks
       (NW1016) anywhere other than the known remote-batch path;
    3. runs the component under NetWasm's pinned Node host and requires "PASS: netwasm-consumer".

    The NetWasm SDK downloads its host tools (~90 MB) on first restore, and compiling the engine
    takes several minutes, so this gate is opt-in rather than part of ./build.ps1 test.
#>
[CmdletBinding()]
param(
    [string]$PackageDirectory = './artifacts/managed-packages',
    [string]$PackageVersion = '0.0.0-managed-local',
    # NetWasm codegen configuration for the sample. The Ahtola assemblies are the packed Release
    # builds either way. Debug compiles in minutes; Release adds -Oz optimization, which takes over
    # ten minutes and well over 10 GB of memory for the full engine.
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$UseProjectReferences,
    # Headroom for V8 when instantiating the ~85 MB Debug engine module. The current build also runs
    # within Node's default heap, but earlier, larger builds ran out of memory there.
    [int]$NodeHeapMegabytes = 16384
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectDirectory = Join-Path $repoRoot 'samples/NetWasmConsumer'
$project = Join-Path $projectDirectory 'NetWasmConsumer.csproj'
$obj = Join-Path $projectDirectory 'obj'
$artifacts = Join-Path $repoRoot 'artifacts/netwasm-consumer'
$logDirectory = Join-Path $repoRoot 'artifacts/test-results'

# Reachable NetWasm missing-API warnings that are understood and documented in docs/netwasm.md.
# Remote (Hrana) multi-statement command text still goes through AhtolaBatch : DbBatch.
$allowedMissingApiMethods = @(
    'Ahtola.Data.Sqlite.SqliteCommand::ExecuteAhtolaRemoteBatch',
    'Ahtola.Data.Sqlite.SqliteCommand+<ExecuteAhtolaRemoteBatchAsync>'
)

function Get-AbsolutePath([string]$Path) {
    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }
    return [System.IO.Path]::GetFullPath((Join-Path $repoRoot $Path))
}

function Invoke-Checked([string]$Description, [string[]]$Arguments) {
    $output = & dotnet @Arguments 2>&1 | ForEach-Object { "$_" }
    $output | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
    return $output
}

New-Item -ItemType Directory -Path $obj, $artifacts, $logDirectory -Force | Out-Null

$properties = @("-p:AhtolaPackageVersion=$PackageVersion")
$restoreArguments = @('restore', $project)
if ($UseProjectReferences) {
    $properties += '-p:AhtolaNetWasmUseProjectReferences=true'
} else {
    $packageDirectory = Get-AbsolutePath $PackageDirectory
    if (-not (Test-Path -LiteralPath $packageDirectory -PathType Container)) {
        throw "Package directory '$packageDirectory' does not exist. Run ./build.ps1 pack first, or pass -UseProjectReferences."
    }

    $config = Join-Path $obj 'netwasm-consumer.nuget.config'
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="managed-package" value="$packageDirectory" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
"@ | Set-Content -LiteralPath $config -Encoding utf8

    # A dedicated global-packages folder keeps the NetWasm toolchain cached between runs, while the
    # locally packed Ahtola packages (re-packed under one fixed version) are always evicted.
    $globalPackages = Join-Path $artifacts 'packages'
    New-Item -ItemType Directory -Path $globalPackages -Force | Out-Null
    Get-ChildItem -LiteralPath $globalPackages -Directory -Filter 'devolutions.ahtola.*' |
        Remove-Item -Recurse -Force
    $restoreArguments += @('--configfile', $config, '--packages', $globalPackages)
}

Invoke-Checked 'NetWasm consumer restore' ($restoreArguments + $properties) | Out-Null

$buildOutput = Invoke-Checked 'NetWasm consumer build' (@(
        'build', $project,
        '--no-restore',
        '--configuration', $Configuration
    ) + $properties)
$buildOutput | Set-Content -LiteralPath (Join-Path $logDirectory 'netwasm-consumer-build.log') -Encoding utf8

$unexpected = @(
    $buildOutput |
        Where-Object { $_ -match 'warning NW\d+' } |
        Where-Object {
            $line = $_
            -not ($line -match 'warning NW1016' -and ($allowedMissingApiMethods | Where-Object { $line.Contains($_) }))
        } |
        Sort-Object -Unique
)
if ($unexpected.Count -ne 0) {
    throw "NetWasm reported reachable APIs it does not provide:`n$($unexpected -join "`n")"
}

$binDirectory = Join-Path $projectDirectory "bin/$Configuration/net10.0-netwasm"
$descriptorPath = Join-Path $binDirectory 'NetWasmConsumer.netwasm.execution.json'
$requestPath = Join-Path $binDirectory 'NetWasmConsumer.netwasm.request.json'
$resultPath = Join-Path $artifacts 'netwasm-consumer.result.json'
$descriptor = Get-Content -LiteralPath $descriptorPath -Raw | ConvertFrom-Json

# NetWasm 0.15.2's local Node host compares realpath() results against "<root>/" when deciding
# whether a file is inside a preopened directory. On Windows realpath() returns backslashes, so
# every file under the working or temporary directory is refused (EACCES). Until the host is fixed
# upstream, run a copy of the launcher with that one comparison separator-normalized. The copy is
# only made when the exact faulty expression is present, so a fixed host runs unmodified.
# Upstream: https://github.com/zion-sati/NetWasm/issues/274
if ($IsWindows) {
    $launcher = Get-Content -LiteralPath $descriptor.launcherPath -Raw
    $faulty = 'return real === realRoot || real.startsWith(realRoot.endsWith("/") ? realRoot : `${realRoot}/`);'
    if ($launcher.Contains($faulty)) {
        $normalized = '{ const normalize = value => value.replaceAll("\\", "/"); real = normalize(real); const root = normalize(realRoot); return real === root || real.startsWith(root.endsWith("/") ? root : `${root}/`); }'
        $patchedLauncher = Join-Path (Split-Path -Parent $descriptor.launcherPath) 'netwasm.host.windows-paths.mjs'
        Set-Content -LiteralPath $patchedLauncher -Value $launcher.Replace($faulty, $normalized) -Encoding utf8 -NoNewline
        $descriptor.launcherPath = $patchedLauncher
        $descriptorPath = Join-Path $binDirectory 'NetWasmConsumer.netwasm.execution.windows-paths.json'
        $descriptor | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $descriptorPath -Encoding utf8
        Write-Host 'Using a Windows path-normalized copy of the NetWasm launcher (upstream preopen containment bug).'
    }
}

$previousNodeOptions = $env:NODE_OPTIONS
$env:NODE_OPTIONS = "--max-old-space-size=$NodeHeapMegabytes"
try {
    $runOutput = & $descriptor.hostExecutablePath $descriptor.launcherPath `
        --netwasm-execution --forward-command-result `
        --descriptor $descriptorPath `
        --request $requestPath `
        --result $resultPath `
        --replace-result -- 2>&1 | ForEach-Object { "$_" }
    $exitCode = $LASTEXITCODE
} finally {
    $env:NODE_OPTIONS = $previousNodeOptions
}

$runOutput | ForEach-Object { Write-Host $_ }
$runOutput | Set-Content -LiteralPath (Join-Path $logDirectory 'netwasm-consumer-run.log') -Encoding utf8
if ($exitCode -ne 0 -or -not ($runOutput -contains 'PASS: netwasm-consumer')) {
    throw "NetWasm consumer probe failed (exit code $exitCode)."
}

Write-Host 'NetWasm consumer probe passed.'
