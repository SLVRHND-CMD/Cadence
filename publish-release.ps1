[CmdletBinding()]
param(
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"

$nativeBuildDir = Join-Path $PSScriptRoot "build-native"
$nativeHookDll = Join-Path $nativeBuildDir "Release\ConsoleModePro.Hook.x64.dll"
$nativeDriversDll = Join-Path $nativeBuildDir "Release\ConsoleModePro.Drivers.x64.dll"
$projectPath = Join-Path $PSScriptRoot "src\ConsoleModePro\ConsoleModePro.csproj"
$releasesDir = Join-Path $PSScriptRoot "releases"
$previousDir = Join-Path $releasesDir "previous"
$stagingDir = Join-Path $releasesDir ".staging"
$latestExe = Join-Path $releasesDir "ConsoleModePro.exe"
$latestHookDll = Join-Path $releasesDir "ConsoleModePro.Hook.x64.dll"
$latestDriversDll = Join-Path $releasesDir "ConsoleModePro.Drivers.x64.dll"
$previousExe = Join-Path $previousDir "ConsoleModePro.exe"
$previousHookDll = Join-Path $previousDir "ConsoleModePro.Hook.x64.dll"
$previousDriversDll = Join-Path $previousDir "ConsoleModePro.Drivers.x64.dll"

# Guard against replacing a running release executable.
$running = Get-Process -Name "ConsoleModePro" -ErrorAction SilentlyContinue
foreach ($proc in $running) {
    try {
        if ($proc.Path -and [string]::Equals($proc.Path, $latestExe, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "ConsoleMode Pro is currently running from '$latestExe'. Please exit it from the system tray first."
        }
    }
    catch [System.ComponentModel.Win32Exception] {
        # Ignore access errors when inspecting other processes.
    }
}

Write-Host "Configuring and building native C++20 hook & VRR driver DLLs (Release x64)..."
& cmake -S $PSScriptRoot -B $nativeBuildDir -A x64
if ($LASTEXITCODE -ne 0) {
    throw "cmake configure failed with exit code $LASTEXITCODE."
}

& cmake --build $nativeBuildDir --config Release
if ($LASTEXITCODE -ne 0) {
    throw "cmake build failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $nativeHookDll)) {
    throw "Expected native hook DLL not found at '$nativeHookDll'."
}
if (-not (Test-Path -LiteralPath $nativeDriversDll)) {
    throw "Expected native drivers DLL not found at '$nativeDriversDll'."
}

if (Test-Path -LiteralPath $stagingDir) {
    Remove-Item -LiteralPath $stagingDir -Recurse -Force
}

$publishArgs = @(
    "publish", $projectPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:PublishReadyToRun=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-m:1",
    "-p:UseSharedCompilation=false",
    "-o", $stagingDir
)

if ($NoRestore) {
    $publishArgs += "--no-restore"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$stagedExe = Join-Path $stagingDir "ConsoleModePro.exe"
$stagedHookDll = Join-Path $stagingDir "ConsoleModePro.Hook.x64.dll"
$stagedDriversDll = Join-Path $stagingDir "ConsoleModePro.Drivers.x64.dll"
if (-not (Test-Path -LiteralPath $stagedExe)) {
    throw "Expected published executable was not found at '$stagedExe'."
}
if (-not (Test-Path -LiteralPath $stagedHookDll)) {
    Copy-Item -LiteralPath $nativeHookDll -Destination $stagedHookDll -Force
}
if (-not (Test-Path -LiteralPath $stagedDriversDll)) {
    Copy-Item -LiteralPath $nativeDriversDll -Destination $stagedDriversDll -Force
}

New-Item -ItemType Directory -Path $releasesDir -Force | Out-Null
New-Item -ItemType Directory -Path $previousDir -Force | Out-Null

$savedPrevious = $false
if (Test-Path -LiteralPath $latestExe) {
    Move-Item -LiteralPath $latestExe -Destination $previousExe -Force
    $savedPrevious = $true
}
if (Test-Path -LiteralPath $latestHookDll) {
    Move-Item -LiteralPath $latestHookDll -Destination $previousHookDll -Force
}
if (Test-Path -LiteralPath $latestDriversDll) {
    Move-Item -LiteralPath $latestDriversDll -Destination $previousDriversDll -Force
}

Move-Item -LiteralPath $stagedExe -Destination $latestExe -Force
Move-Item -LiteralPath $stagedHookDll -Destination $latestHookDll -Force
Move-Item -LiteralPath $stagedDriversDll -Destination $latestDriversDll -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "LICENSE") -Destination (Join-Path $releasesDir "LICENSE") -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot "NOTICE.md") -Destination (Join-Path $releasesDir "NOTICE.md") -Force

if (Test-Path -LiteralPath $stagingDir) {
    Remove-Item -LiteralPath $stagingDir -Recurse -Force
}

$exeMb = [Math]::Round((Get-Item -LiteralPath $latestExe).Length / 1MB, 2)
$hookKb = [Math]::Round((Get-Item -LiteralPath $latestHookDll).Length / 1KB, 1)
$drvKb = [Math]::Round((Get-Item -LiteralPath $latestDriversDll).Length / 1KB, 1)
Write-Host "Published ConsoleMode Pro release: $latestExe ($exeMb MB) + Hook ($hookKb KB) + Drivers ($drvKb KB)"
if ($savedPrevious) {
    Write-Host "Backed up previous release to: $previousDir"
}
