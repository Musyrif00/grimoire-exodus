[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",

    [string]$OutputDirectory
)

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
$source = Join-Path $PSScriptRoot "RuffleBridgeResponsivenessSmoke.cs"
$client = Join-Path $outputDirectory "Grimoire Exodus.exe"
$clientProbe = Join-Path $outputDirectory "Grimoire.dll"
$smokeExecutable = Join-Path $outputDirectory "RuffleBridgeResponsivenessSmoke-$PID.exe"
$axInterop = Join-Path $outputDirectory "AxInterop.ShockwaveFlashObjects.dll"
$json = Join-Path $outputDirectory "Newtonsoft.Json.dll"
$webViewCore = Join-Path $outputDirectory "Microsoft.Web.WebView2.Core.dll"
$webViewWinForms = Join-Path $outputDirectory "Microsoft.Web.WebView2.WinForms.dll"
$ruffleRuntime = Join-Path $outputDirectory "Ruffle\ruffle.js"
$rufflePage = Join-Path $outputDirectory "Resources\Ruffle\index.html"

foreach ($requiredPath in @($compiler, $source, $client, $axInterop, $json, $webViewCore, $webViewWinForms, $ruffleRuntime, $rufflePage)) {
    if (-not (Test-Path -LiteralPath $requiredPath)) {
        throw "Required Ruffle responsiveness-test input was not found: $requiredPath"
    }
}
if (Test-Path -LiteralPath $clientProbe) {
    throw "The smoke test will not overwrite the existing assembly probe: $clientProbe"
}

Copy-Item -LiteralPath $client -Destination $clientProbe
try {
    & $compiler /nologo /target:exe /platform:x86 "/reference:$client" "/reference:$axInterop" "/reference:$json" "/reference:$webViewCore" "/reference:$webViewWinForms" /reference:System.Windows.Forms.dll "/out:$smokeExecutable" $source
    if ($LASTEXITCODE -ne 0) {
        throw "Compiling the Ruffle responsiveness smoke test failed with exit code $LASTEXITCODE."
    }

    Push-Location $outputDirectory
    try {
        & $smokeExecutable
        if ($LASTEXITCODE -ne 0) {
            throw "Ruffle responsiveness smoke test failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }
}
finally {
    foreach ($temporaryPath in @($smokeExecutable, $clientProbe)) {
        if (Test-Path -LiteralPath $temporaryPath) {
            Remove-Item -LiteralPath $temporaryPath -Force
        }
    }
}
