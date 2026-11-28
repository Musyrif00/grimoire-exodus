[CmdletBinding()]
param()

# Verifies the pinned native Ruffle engine runtime staged by exodus.ps1.
# The first run needs network access. The engine is never executed.

$ErrorActionPreference = "Stop"
$rootDirectory = Split-Path -Parent $PSScriptRoot
. (Join-Path $rootDirectory "exodus.ps1")
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:DownloadCount = 0
$originalDownload = ${function:Invoke-VerifiedDownload}
function Invoke-VerifiedDownload([string]$Uri, [string]$Destination, [string]$ExpectedHash, [string]$Description) {
    if ($script:BlockDownloads) {
        throw "Unexpected download of $Description."
    }
    $script:DownloadCount++
    & $originalDownload $Uri $Destination $ExpectedHash $Description
}

function Assert-Rejected([scriptblock]$Action, [string]$Description) {
    $rejected = $false
    try {
        & $Action
    }
    catch {
        $rejected = $true
    }
    if (-not $rejected) {
        throw "$Description was not rejected."
    }
}

function Set-FlippedByte([string]$Path, [long]$Offset) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $stream.Position = $Offset
        $value = $stream.ReadByte()
        $stream.Position = $Offset
        $stream.WriteByte([byte]($value -bxor 0xFF))
    }
    finally {
        $stream.Dispose()
    }
}

function New-TestZip([string]$Path, [string[]]$EntryNames) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew)
    try {
        $zip = New-Object IO.Compression.ZipArchive($stream, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in $EntryNames) {
                $writer = New-Object IO.StreamWriter($zip.CreateEntry($name).Open())
                try {
                    $writer.Write("synthetic")
                }
                finally {
                    $writer.Dispose()
                }
            }
        }
        finally {
            $zip.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

$runtimeDirectory = $script:NativeRuffleRuntimePath
$exePath = Join-Path $runtimeDirectory $script:NativeRuffleExeName
$licensePath = Join-Path $runtimeDirectory "LICENSE"
$testDirectory = Join-Path ([IO.Path]::GetTempPath()) ("grimoire-native-ruffle-test-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $testDirectory | Out-Null

try {
    # Staging (network on first run only).
    $script:BlockDownloads = $false
    Get-NativeRuffleRuntime | Out-Null
    Write-Host "Initial staging downloads: $($script:DownloadCount)" -ForegroundColor DarkGray

    # Staged hashes.
    $expectedFiles = Get-NativeRuffleRuntimeFiles
    foreach ($entry in $expectedFiles.GetEnumerator()) {
        Assert-FileHash (Join-Path $runtimeDirectory $entry.Key) $entry.Value "Staged native Ruffle file $($entry.Key)"
    }
    Assert-FileHash (Join-Path $rootDirectory ".tools\cache\grimcodex-engine-v1.1.0.zip") `
        "1DE733F2694D30E4DA7206801EA665A40F17885314BBB1DE6E58F7EFCE815D40" "Cached native Ruffle archive"
    Assert-PeMachine $exePath 0x8664 "Staged native Ruffle engine"
    Assert-SingleEntryArchive (Join-Path $rootDirectory ".tools\cache\grimcodex-engine-v1.1.0.zip") "grimcodex-engine.exe" "Cached native Ruffle archive"

    # SOURCE.txt matches the plan text exactly (ASCII, CRLF).
    $expectedSource = (@(
        "grimcodex-engine.exe is GPL-3.0 software (see LICENSE; upstream Ruffle notices in LICENSE-RUFFLE.md).",
        "Corresponding source: https://github.com/zsxbb/grimcodex-ruffle",
        "Tag: v1.1.0",
        "Commit: e769d8fa2eb51d2d38f9ca9d3ec6bedc4db6f7e9",
        "Build: engine/ruffle via build.ps1 -Profile dist -UsePgo (Rust 1.99.0, engine/pgo/aqw.profdata.zip)",
        "Archive SHA-256: 1DE733F2694D30E4DA7206801EA665A40F17885314BBB1DE6E58F7EFCE815D40",
        "Executable SHA-256: 2C18C50991D7ED41D93B88C8C89F25D3AF8C3A6ED8D206BBD209779F48A2A26D"
    ) -join "`r`n") + "`r`n"
    $expectedSourceBytes = [Text.Encoding]::ASCII.GetBytes($expectedSource)
    $actualSourceBytes = [IO.File]::ReadAllBytes((Join-Path $runtimeDirectory "SOURCE.txt"))
    if ([Convert]::ToBase64String($actualSourceBytes) -ne [Convert]::ToBase64String($expectedSourceBytes)) {
        throw "SOURCE.txt does not match the required text exactly."
    }

    # A verified staging is reused without any download.
    $script:BlockDownloads = $true
    Get-NativeRuffleRuntime | Out-Null

    # A tampered staged license is replaced from the verified cache without a download.
    Set-FlippedByte $licensePath 100
    Assert-Rejected { Assert-FileHash $licensePath $script:NativeRuffleLicenseHash "Tampered staged license" } "A staged license with a changed byte"
    Get-NativeRuffleRuntime | Out-Null
    Assert-FileHash $licensePath $script:NativeRuffleLicenseHash "Restored staged license"

    # A flipped byte in the executable fails Assert-FileHash.
    $tamperedExe = Join-Path $testDirectory "tampered.exe"
    Copy-Item -LiteralPath $exePath -Destination $tamperedExe
    Set-FlippedByte $tamperedExe 4096
    Assert-Rejected { Assert-FileHash $tamperedExe $script:NativeRuffleExeHash "Tampered engine" } "An engine with a flipped byte"

    # A license copy with a changed byte is rejected.
    $tamperedLicense = Join-Path $testDirectory "LICENSE-RUFFLE.md"
    Copy-Item -LiteralPath (Join-Path $runtimeDirectory "LICENSE-RUFFLE.md") -Destination $tamperedLicense
    Set-FlippedByte $tamperedLicense 10
    Assert-Rejected { Assert-FileHash $tamperedLicense $script:NativeRuffleUpstreamLicenseHash "Tampered upstream license" } "An upstream license with a changed byte"

    # A PE image with its machine field patched to x86 (0x014C) fails Assert-PeMachine.
    $x86Exe = Join-Path $testDirectory "x86.exe"
    Copy-Item -LiteralPath $exePath -Destination $x86Exe
    $stream = [IO.File]::Open($x86Exe, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $reader = New-Object IO.BinaryReader($stream)
        $stream.Position = 0x3C
        $peOffset = $reader.ReadInt32()
        $stream.Position = $peOffset + 4
        $writer = New-Object IO.BinaryWriter($stream)
        $writer.Write([UInt16]0x014C)
        $writer.Flush()
    }
    finally {
        $stream.Dispose()
    }
    Assert-PeMachine $exePath 0x8664 "Unpatched engine"
    Assert-Rejected { Assert-PeMachine $x86Exe 0x8664 "Patched engine" } "A PE image with machine 0x014C"
    $notPe = Join-Path $testDirectory "not-pe.exe"
    [IO.File]::WriteAllBytes($notPe, (New-Object byte[] 256))
    Assert-Rejected { Assert-PeMachine $notPe 0x8664 "Non-PE file" } "A non-PE file"

    # Archive shape checks.
    $twoEntryZip = Join-Path $testDirectory "two-entry.zip"
    New-TestZip $twoEntryZip @("grimcodex-engine.exe", "extra.dll")
    Assert-Rejected { Assert-SingleEntryArchive $twoEntryZip "grimcodex-engine.exe" "Two-entry archive" } "A two-entry archive"
    $traversalZip = Join-Path $testDirectory "traversal.zip"
    New-TestZip $traversalZip @("..\grimcodex-engine.exe")
    Assert-Rejected { Assert-SingleEntryArchive $traversalZip "grimcodex-engine.exe" "Traversal archive" } "An archive entry with ..\"
    $nestedZip = Join-Path $testDirectory "nested.zip"
    New-TestZip $nestedZip @("bin/grimcodex-engine.exe")
    Assert-Rejected { Assert-SingleEntryArchive $nestedZip "grimcodex-engine.exe" "Nested archive" } "An archive entry with a directory"
    $wrongNameZip = Join-Path $testDirectory "wrong-name.zip"
    New-TestZip $wrongNameZip @("other.exe")
    Assert-Rejected { Assert-SingleEntryArchive $wrongNameZip "grimcodex-engine.exe" "Wrong-name archive" } "An archive with the wrong entry name"
    $goodZip = Join-Path $testDirectory "good.zip"
    New-TestZip $goodZip @("grimcodex-engine.exe")
    Assert-SingleEntryArchive $goodZip "grimcodex-engine.exe" "Synthetic single-entry archive"

    $script:BlockDownloads = $false
    Write-Host "Native Ruffle runtime test passed (downloads this run: $($script:DownloadCount))." -ForegroundColor Green
}
finally {
    $resolvedTestDirectory = [IO.Path]::GetFullPath($testDirectory)
    $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if ($resolvedTestDirectory.StartsWith($temporaryRoot, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $resolvedTestDirectory)) {
        Remove-Item -LiteralPath $resolvedTestDirectory -Recurse -Force
    }
}
