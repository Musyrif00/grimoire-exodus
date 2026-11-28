[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",

    [string]$OutputDirectory
)

# Fake-engine suite for the native Ruffle bridge. The real grimcodex engine is
# never started: a fake engine speaks the pipe protocol in process and as its
# own executable started through the real launcher and job object.
$ErrorActionPreference = "Stop"
$rootDirectory = Split-Path -Parent $PSScriptRoot
$outputDirectory = if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    Join-Path $rootDirectory "app\bin\$Configuration"
}
else {
    [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($OutputDirectory)) {
        $OutputDirectory
    } else {
        Join-Path $rootDirectory $OutputDirectory
    }))
}
$compiler = Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe"
$smokeSource = Join-Path $PSScriptRoot "NativeRuffleBridgeSmoke.cs"
$fakeSource = Join-Path $PSScriptRoot "FakeNativeRuffleEngine.cs"
$client = Join-Path $outputDirectory "Grimoire Exodus.exe"
$clientProbe = Join-Path $outputDirectory "Grimoire.dll"
$smokeName = "NativeRuffleBridgeSmoke-$PID.exe"
$smokeExecutable = Join-Path $outputDirectory $smokeName
$fakeExecutable = Join-Path $outputDirectory "FakeNativeRuffleEngine-$PID.exe"
$axInterop = Join-Path $outputDirectory "AxInterop.ShockwaveFlashObjects.dll"
$interop = Join-Path $outputDirectory "Interop.ShockwaveFlashObjects.dll"
$json = Join-Path $outputDirectory "Newtonsoft.Json.dll"

foreach ($requiredPath in @($compiler, $smokeSource, $fakeSource, $client, $axInterop, $interop, $json)) {
    if (-not (Test-Path -LiteralPath $requiredPath)) {
        throw "Required native Ruffle bridge test input was not found: $requiredPath"
    }
}
if (Test-Path -LiteralPath $clientProbe) {
    throw "The smoke test will not overwrite the existing assembly probe: $clientProbe"
}

$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$modsCopy = Join-Path $temporaryRoot ("grimoire-native-ruffle-mods-" + [Guid]::NewGuid().ToString("N"))

Copy-Item -LiteralPath $client -Destination $clientProbe
try {
    & $compiler /nologo /target:winexe /platform:anycpu "/reference:$json" "/out:$fakeExecutable" $fakeSource
    if ($LASTEXITCODE -ne 0) {
        throw "Compiling the fake native Ruffle engine failed with exit code $LASTEXITCODE."
    }
    & $compiler /nologo /target:exe /platform:x86 /main:NativeRuffleBridgeSmoke "/reference:$client" "/reference:$axInterop" "/reference:$interop" "/reference:$json" /reference:System.Windows.Forms.dll "/out:$smokeExecutable" $smokeSource $fakeSource
    if ($LASTEXITCODE -ne 0) {
        throw "Compiling the native Ruffle bridge smoke test failed with exit code $LASTEXITCODE."
    }

    Push-Location $outputDirectory
    try {
        & $smokeExecutable --fake-engine $fakeExecutable
        if ($LASTEXITCODE -ne 0) {
            throw "Native Ruffle bridge smoke test failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    # The Mods refusal and integrity checks create RuffleNative\ and Mods\
    # in the application folder, so they run against a temporary copy of the
    # output's top-level assemblies, never against the build output itself.
    New-Item -ItemType Directory -Path $modsCopy | Out-Null
    Get-ChildItem -LiteralPath $outputDirectory -File -Filter "*.dll" | Copy-Item -Destination $modsCopy
    Copy-Item -LiteralPath $smokeExecutable -Destination $modsCopy
    Push-Location $modsCopy
    try {
        & (Join-Path $modsCopy $smokeName) --mods-refusal
        if ($LASTEXITCODE -ne 0) {
            throw "Native Ruffle Mods refusal test failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }
}
finally {
    foreach ($temporaryPath in @($smokeExecutable, $fakeExecutable, $clientProbe)) {
        if (Test-Path -LiteralPath $temporaryPath) {
            Remove-Item -LiteralPath $temporaryPath -Force
        }
    }
    $resolvedCopy = [IO.Path]::GetFullPath($modsCopy)
    if ($resolvedCopy.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $resolvedCopy)) {
        Remove-Item -LiteralPath $resolvedCopy -Recurse -Force
    }
}
