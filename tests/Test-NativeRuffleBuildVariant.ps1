[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [string]$OutputDirectory
)

# Verifies the native Ruffle build variant (exodus.ps1 build -Variant Ruffle):
# manifest parity, output layout, assembly identity, x86 preference, the
# embedded manifest, the runtime marker, and the RuffleNative payload hashes.
# The engine is never executed and the client is never launched.

$ErrorActionPreference = "Stop"
# Dot-sourcing exodus.ps1 rebinds its parameters (Configuration, OutputDirectory)
# in this scope, so capture this script's arguments first.
$testConfiguration = $Configuration
$requestedOutputDirectory = $OutputDirectory
$rootDirectory = Split-Path -Parent $PSScriptRoot
. (Join-Path $rootDirectory "exodus.ps1")
$ErrorActionPreference = "Stop"

$flashClsid = "D27CDB6E-AE6D-11CF-96B8-444553540000"
$asmNamespace = "urn:schemas-microsoft-com:asm.v1"
$flashManifestFile = Join-Path $rootDirectory "app\Grimoire.manifest"
$variantManifestFile = Join-Path $rootDirectory "app\Grimoire.NativeRuffle.manifest"
$engineProcessSource = Join-Path $rootDirectory "app\Grimoire.Clients\NativeRuffle\NativeRuffleEngineProcess.cs"
$variantExecutableName = Get-BrandedExecutableName "Ruffle"
$flashExecutableName = Get-BrandedExecutableName "Flash"

function Write-Pass([string]$Message) {
    Write-Host "PASS: $Message" -ForegroundColor Green
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        throw "FAIL: $Message"
    }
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
        throw "FAIL: $Description was not rejected."
    }
}

function Get-NormalizedManifestXml([string]$Path, [bool]$RemoveFlashFile) {
    $document = New-Object Xml.XmlDocument
    $document.PreserveWhitespace = $false
    $document.Load($Path)
    $namespaces = New-Object Xml.XmlNamespaceManager($document.NameTable)
    $namespaces.AddNamespace("asm", $asmNamespace)
    foreach ($comment in @($document.SelectNodes("//comment()"))) {
        [void]$comment.ParentNode.RemoveChild($comment)
    }
    if ($RemoveFlashFile) {
        $flashFiles = @($document.SelectNodes("/asm:assembly/asm:file[@name='Flash.ocx']", $namespaces))
        Assert-True ($flashFiles.Count -eq 1) "Grimoire.manifest must declare exactly one Flash.ocx <file> element."
        [void]$flashFiles[0].ParentNode.RemoveChild($flashFiles[0])
    }
    return $document.OuterXml
}

function Get-ManifestVersion([string]$Path) {
    $document = New-Object Xml.XmlDocument
    $document.Load($Path)
    $namespaces = New-Object Xml.XmlNamespaceManager($document.NameTable)
    $namespaces.AddNamespace("asm", $asmNamespace)
    $identities = @($document.SelectNodes("/asm:assembly/asm:assemblyIdentity[@name='Grimoire.Exodus']", $namespaces))
    Assert-True ($identities.Count -eq 1) "$(Split-Path -Leaf $Path) must have exactly one Grimoire.Exodus assemblyIdentity."
    return $identities[0].GetAttribute("version")
}

function Assert-NoFlashComText([string]$Text, [string]$Description) {
    Assert-True ($Text.IndexOf("Flash.ocx", [StringComparison]::OrdinalIgnoreCase) -lt 0) "$Description mentions Flash.ocx."
    Assert-True ($Text.IndexOf($flashClsid, [StringComparison]::OrdinalIgnoreCase) -lt 0) "$Description contains the Flash CLSID."
    Assert-True ($Text.IndexOf("comClass", [StringComparison]::OrdinalIgnoreCase) -lt 0) "$Description declares a COM class."
}

function Get-PeClrInfo([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $reader = New-Object IO.BinaryReader($stream)
        Assert-True ($reader.ReadUInt16() -eq 0x5A4D) "$Path has no MZ header."
        $stream.Position = 0x3C
        $peOffset = $reader.ReadInt32()
        $stream.Position = $peOffset
        Assert-True ($reader.ReadUInt32() -eq 0x00004550) "$Path has no PE signature."
        $machine = [int]$reader.ReadUInt16()
        $sectionCount = [int]$reader.ReadUInt16()
        $stream.Position = $peOffset + 20
        $optionalHeaderSize = [int]$reader.ReadUInt16()
        $optionalHeaderOffset = $peOffset + 24
        $stream.Position = $optionalHeaderOffset
        $magic = [int]$reader.ReadUInt16()
        $dataDirectoryOffset = if ($magic -eq 0x10B) { $optionalHeaderOffset + 96 } else { $optionalHeaderOffset + 112 }
        $stream.Position = $dataDirectoryOffset + (14 * 8)
        $clrRva = $reader.ReadUInt32()
        $clrSize = $reader.ReadUInt32()
        Assert-True ($clrRva -ne 0 -and $clrSize -ne 0) "$Path has no CLR header."

        $clrFileOffset = -1
        $sectionTable = $optionalHeaderOffset + $optionalHeaderSize
        for ($index = 0; $index -lt $sectionCount; $index++) {
            $stream.Position = $sectionTable + ($index * 40) + 8
            $virtualSize = $reader.ReadUInt32()
            $virtualAddress = $reader.ReadUInt32()
            $rawSize = $reader.ReadUInt32()
            $rawPointer = $reader.ReadUInt32()
            $span = [Math]::Max([long]$virtualSize, [long]$rawSize)
            if ($clrRva -ge $virtualAddress -and $clrRva -lt ($virtualAddress + $span)) {
                $clrFileOffset = [long]$clrRva - $virtualAddress + $rawPointer
                break
            }
        }
        Assert-True ($clrFileOffset -ge 0) "$Path CLR header is outside every section."
        $stream.Position = $clrFileOffset + 16
        $corFlags = $reader.ReadUInt32()
        return [pscustomobject]@{ Machine = $machine; Magic = $magic; CorFlags = $corFlags }
    }
    finally {
        $stream.Dispose()
    }
}

if (-not ("GrimoireVariantResourceReader" -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class GrimoireVariantResourceReader
{
    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const uint LoadLibraryAsImageResource = 0x00000020;
    private static readonly IntPtr RtManifest = new IntPtr(24);

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryEx(string fileName, IntPtr reserved, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("kernel32.dll", EntryPoint = "FindResourceW", SetLastError = true)]
    private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr data);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr module, IntPtr resource);

    public static byte[] ReadManifest(string path, int resourceId)
    {
        IntPtr module = LoadLibraryEx(path, IntPtr.Zero, LoadLibraryAsDatafile | LoadLibraryAsImageResource);
        if (module == IntPtr.Zero)
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        try
        {
            IntPtr resource = FindResource(module, new IntPtr(resourceId), RtManifest);
            if (resource == IntPtr.Zero)
            {
                return null;
            }
            uint size = SizeofResource(module, resource);
            IntPtr data = LoadResource(module, resource);
            IntPtr pointer = data == IntPtr.Zero ? IntPtr.Zero : LockResource(data);
            if (pointer == IntPtr.Zero || size == 0)
            {
                return null;
            }
            byte[] bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, (int)size);
            return bytes;
        }
        finally
        {
            FreeLibrary(module);
        }
    }
}
'@
}

function Get-EmbeddedManifestText([string]$Path) {
    $bytes = [GrimoireVariantResourceReader]::ReadManifest($Path, 1)
    Assert-True ($null -ne $bytes) "$(Split-Path -Leaf $Path) has no RT_MANIFEST resource with id 1."
    return [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
}

function Get-BuildVariantMarker([string]$Path) {
    # Reflection-only load from bytes in a separate Windows PowerShell process:
    # nothing executes, no file lock outlives the check, and the Flash and Ruffle
    # executables (same Grimoire identity) never share an AppDomain.
    $windowsPowerShell = Join-Path $env:WINDIR "System32\WindowsPowerShell\v1.0\powershell.exe"
    $result = & $windowsPowerShell -NoProfile -NonInteractive -Command {
        param([string]$AssemblyPath)
        $assembly = [Reflection.Assembly]::ReflectionOnlyLoad([IO.File]::ReadAllBytes($AssemblyPath))
        # GetType by name can fail in the reflection-only context when unrelated
        # dependencies are not preloaded; GetTypes still returns loadable types.
        $types = try {
            $assembly.GetTypes()
        }
        catch [Reflection.ReflectionTypeLoadException] {
            $_.Exception.Types
        }
        $type = @($types | Where-Object { $null -ne $_ -and $_.FullName -ceq "Grimoire.BuildVariant" }) | Select-Object -First 1
        if ($null -eq $type) {
            throw "Grimoire.BuildVariant was not found."
        }
        $field = $type.GetField("NativeRuffle", [Reflection.BindingFlags]"NonPublic,Static")
        if ($null -eq $field -or -not $field.IsLiteral) {
            throw "Grimoire.BuildVariant.NativeRuffle is not a constant."
        }
        [string]$field.GetRawConstantValue()
    } -args $Path
    if ($LASTEXITCODE -ne 0) {
        throw "FAIL: Reading the BuildVariant marker from $(Split-Path -Leaf $Path) failed with exit code $LASTEXITCODE."
    }
    return [string]($result | Select-Object -Last 1)
}

function Remove-ContainedDirectory([string]$Path, [string]$Root) {
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    $resolvedRoot = [IO.Path]::GetFullPath($Root)
    if ($resolvedPath.StartsWith($resolvedRoot, [StringComparison]::OrdinalIgnoreCase) -and
        $resolvedPath.Length -gt $resolvedRoot.Length -and
        (Test-Path -LiteralPath $resolvedPath)) {
        Remove-Item -LiteralPath $resolvedPath -Recurse -Force
    }
}

# ---------------------------------------------------------------------------
# Static checks (no build needed)
# ---------------------------------------------------------------------------
foreach ($requiredInput in @($flashManifestFile, $variantManifestFile, $engineProcessSource)) {
    Assert-True (Test-Path -LiteralPath $requiredInput -PathType Leaf) "Required input is missing: $requiredInput"
}

$expectedVariantXml = Get-NormalizedManifestXml $flashManifestFile $true
$actualVariantXml = Get-NormalizedManifestXml $variantManifestFile $false
Assert-True ($expectedVariantXml -ceq $actualVariantXml) "Grimoire.NativeRuffle.manifest is not Grimoire.manifest without the Flash.ocx <file> element."
Write-Pass "Grimoire.NativeRuffle.manifest equals Grimoire.manifest minus the Flash.ocx <file> element (XML compare)."

$flashManifestVersion = Get-ManifestVersion $flashManifestFile
$variantManifestVersion = Get-ManifestVersion $variantManifestFile
Assert-True ($flashManifestVersion -eq $variantManifestVersion) "Manifest versions differ: $flashManifestVersion vs $variantManifestVersion."
Write-Pass "Both manifests carry assemblyIdentity version $variantManifestVersion."

Assert-NoFlashComText ([IO.File]::ReadAllText($variantManifestFile)) "Grimoire.NativeRuffle.manifest"
Write-Pass "Grimoire.NativeRuffle.manifest has no Flash.ocx, Flash CLSID, or comClass text."

$engineSource = [IO.File]::ReadAllText($engineProcessSource)
$sourceEngineHash = [regex]::Match($engineSource, 'EngineSha256\s*=\s*"(?<hash>[0-9A-Fa-f]{64})"').Groups["hash"].Value
$sourceDirectoryName = [regex]::Match($engineSource, 'RuntimeDirectoryName\s*=\s*"(?<name>[^"]+)"').Groups["name"].Value
$sourceEngineFileName = [regex]::Match($engineSource, 'EngineFileName\s*=\s*"(?<name>[^"]+)"').Groups["name"].Value
Assert-True ($sourceEngineHash -eq $script:NativeRuffleExeHash) "The bridge's EngineSha256 does not match the exodus.ps1 engine pin."
Assert-True ($sourceDirectoryName -ceq "RuffleNative") "The bridge's runtime directory is '$sourceDirectoryName', not 'RuffleNative'."
Assert-True ($sourceEngineFileName -ceq $script:NativeRuffleExeName) "The bridge's engine file name does not match the staged engine name."
Write-Pass "Staging layout and engine pin agree with NativeRuffleEngineProcess (RuffleNative\$($script:NativeRuffleExeName), SHA-256 pin)."

# ---------------------------------------------------------------------------
# Output contract logic on a synthetic copy (Assert-CompleteBuildOutput -Variant Ruffle)
# ---------------------------------------------------------------------------
$variantOutputDirectory = if ([string]::IsNullOrWhiteSpace($requestedOutputDirectory)) {
    Get-DefaultBuildOutputDirectory $testConfiguration "Ruffle"
}
elseif ([IO.Path]::IsPathRooted($requestedOutputDirectory)) {
    [IO.Path]::GetFullPath($requestedOutputDirectory)
}
else {
    [IO.Path]::GetFullPath((Join-Path $rootDirectory $requestedOutputDirectory))
}
$variantExecutable = Join-Path $variantOutputDirectory $variantExecutableName
Assert-True (Test-Path -LiteralPath $variantExecutable -PathType Leaf) "The variant build output was not found: app\bin\$testConfiguration-Ruffle\$variantExecutableName. Run .\exodus.ps1 build -Configuration $testConfiguration -Variant Ruffle first."

$contract = Get-BuildOutputContract "Ruffle"
$temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$syntheticDirectory = Join-Path $temporaryRoot ("grimoire-ruffle-variant-" + [Guid]::NewGuid().ToString("N"))
try {
    foreach ($requiredFile in $contract.RequiredFiles) {
        $destination = Join-Path $syntheticDirectory $requiredFile
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $variantOutputDirectory $requiredFile) -Destination $destination
    }
    foreach ($requiredDirectory in $contract.RequiredDirectories) {
        New-Item -ItemType Directory -Path (Join-Path $syntheticDirectory $requiredDirectory) -Force | Out-Null
    }
    Assert-CompleteBuildOutput $syntheticDirectory "Ruffle"

    foreach ($forbiddenPath in $contract.ForbiddenPaths) {
        $forbiddenFullPath = Join-Path $syntheticDirectory $forbiddenPath
        if ([IO.Path]::GetExtension($forbiddenPath)) {
            [IO.File]::WriteAllText($forbiddenFullPath, "forbidden")
        }
        else {
            New-Item -ItemType Directory -Path $forbiddenFullPath -Force | Out-Null
        }
        Assert-Rejected { Assert-CompleteBuildOutput $syntheticDirectory "Ruffle" } "A variant output containing $forbiddenPath"
        Remove-Item -LiteralPath $forbiddenFullPath -Recurse -Force
    }

    $syntheticSource = Join-Path $syntheticDirectory "RuffleNative\SOURCE.txt"
    $originalSource = [IO.File]::ReadAllBytes($syntheticSource)
    [IO.File]::WriteAllBytes($syntheticSource, [byte[]]($originalSource + [byte]0x20))
    Assert-Rejected { Assert-CompleteBuildOutput $syntheticDirectory "Ruffle" } "A variant output with a modified SOURCE.txt"
    [IO.File]::WriteAllBytes($syntheticSource, $originalSource)

    $syntheticEngine = Join-Path $syntheticDirectory "RuffleNative\$($script:NativeRuffleExeName)"
    $movedEngine = "$syntheticEngine.moved"
    Move-Item -LiteralPath $syntheticEngine -Destination $movedEngine
    Assert-Rejected { Assert-CompleteBuildOutput $syntheticDirectory "Ruffle" } "A variant output without the native engine"
    Move-Item -LiteralPath $movedEngine -Destination $syntheticEngine

    Assert-CompleteBuildOutput $syntheticDirectory "Ruffle"
    Write-Pass "Assert-CompleteBuildOutput -Variant Ruffle accepts the required set and rejects each forbidden path, a tampered SOURCE.txt, and a missing engine."
}
finally {
    Remove-ContainedDirectory $syntheticDirectory $temporaryRoot
}

# ---------------------------------------------------------------------------
# Built variant output
# ---------------------------------------------------------------------------
Assert-CompleteBuildOutput $variantOutputDirectory "Ruffle"
Write-Pass "app\bin\$testConfiguration-Ruffle satisfies the variant output contract (required files, hashes, forbidden paths)."

foreach ($unbrandedName in @("Grimoire.exe", "Grimoire.exe.config", "Grimoire.pdb")) {
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $variantOutputDirectory $unbrandedName))) "The variant output still contains un-renamed $unbrandedName."
}
Write-Pass "Grimoire.exe, .config and .pdb are renamed to Grimoire Exodus Ruffle.*."

$ocxFiles = @(Get-ChildItem -LiteralPath $variantOutputDirectory -Recurse -Force -File -Filter "*.ocx")
Assert-True ($ocxFiles.Count -eq 0) "The variant output contains an .ocx file."
Write-Pass "No .ocx file anywhere in the variant output."

$runtimeFiles = Get-NativeRuffleRuntimeFiles
$nativeDirectory = Join-Path $variantOutputDirectory "RuffleNative"
$stagedNames = @(Get-ChildItem -LiteralPath $nativeDirectory -Force | ForEach-Object { $_.Name } | Sort-Object)
$expectedNames = @($runtimeFiles.Keys | Sort-Object)
Assert-True (($stagedNames -join "|") -ceq ($expectedNames -join "|")) "RuffleNative must contain exactly: $($expectedNames -join ', '). Found: $($stagedNames -join ', ')."
foreach ($entry in $runtimeFiles.GetEnumerator()) {
    Assert-FileHash (Join-Path $nativeDirectory $entry.Key) $entry.Value "Variant RuffleNative\$($entry.Key)"
}
Assert-PeMachine (Join-Path $nativeDirectory $script:NativeRuffleExeName) 0x8664 "Variant native Ruffle engine"
Write-Pass "RuffleNative holds exactly the four pinned files with matching SHA-256 hashes (engine PE x64)."

$assemblyName = [Reflection.AssemblyName]::GetAssemblyName($variantExecutable)
Assert-True ($assemblyName.Name -ceq "Grimoire") "The variant assembly identity is '$($assemblyName.Name)', not 'Grimoire'."
Write-Pass "$variantExecutableName keeps the internal assembly name Grimoire ($($assemblyName.Version))."

$peInfo = Get-PeClrInfo $variantExecutable
Assert-True ($peInfo.Magic -eq 0x10B) ("The variant executable is not PE32 (optional header magic 0x{0:X})." -f $peInfo.Magic)
Assert-True ($peInfo.Machine -eq 0x14C) ("The variant executable machine is 0x{0:X4}, not 0x014C." -f $peInfo.Machine)
Assert-True (($peInfo.CorFlags -band 0x1) -ne 0) "The variant executable is not IL-only."
Assert-True (($peInfo.CorFlags -band 0x20002) -eq 0x20002) ("The variant executable lacks 32BITREQUIRED|32BITPREFERRED (CorFlags 0x{0:X})." -f $peInfo.CorFlags)
Write-Pass ("$variantExecutableName is PE32 AnyCPU with 32-bit preference (CorFlags 0x{0:X})." -f $peInfo.CorFlags)

$variantEmbeddedManifest = Get-EmbeddedManifestText $variantExecutable
Assert-True ($variantEmbeddedManifest.Contains('name="Grimoire.Exodus"')) "The variant RT_MANIFEST is not the Grimoire.Exodus application manifest."
Assert-NoFlashComText $variantEmbeddedManifest "The variant embedded RT_MANIFEST"
Write-Pass "The embedded RT_MANIFEST (id 1) has neither Flash.ocx nor the Flash CLSID."

$variantMarker = Get-BuildVariantMarker $variantExecutable
Assert-True ($variantMarker -eq "True") "BuildVariant.NativeRuffle is '$variantMarker' in the variant executable."
Write-Pass "Runtime marker Grimoire.BuildVariant.NativeRuffle is True in $variantExecutableName."

$variantIntermediate = Join-Path $rootDirectory "app\obj\$testConfiguration-NativeRuffle\Grimoire.exe"
Assert-True (Test-Path -LiteralPath $variantIntermediate -PathType Leaf) "The variant intermediate output app\obj\$testConfiguration-NativeRuffle was not used."
Write-Pass "The variant builds through its own intermediate directory app\obj\$testConfiguration-NativeRuffle."

# ---------------------------------------------------------------------------
# Flash build output, when present: unchanged contract and positive controls
# ---------------------------------------------------------------------------
$flashOutputDirectory = Get-DefaultBuildOutputDirectory $testConfiguration "Flash"
$flashExecutable = Join-Path $flashOutputDirectory $flashExecutableName
if (Test-Path -LiteralPath $flashExecutable -PathType Leaf) {
    Assert-CompleteBuildOutput $flashOutputDirectory "Flash"
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $flashOutputDirectory "RuffleNative"))) "The Flash build output contains RuffleNative."
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $flashOutputDirectory $variantExecutableName))) "The Flash build output contains $variantExecutableName."
    $flashEmbeddedManifest = Get-EmbeddedManifestText $flashExecutable
    Assert-True ($flashEmbeddedManifest.Contains("Flash.ocx") -and
        $flashEmbeddedManifest.IndexOf($flashClsid, [StringComparison]::OrdinalIgnoreCase) -ge 0) "The Flash build RT_MANIFEST lost its Flash.ocx registration-free COM entry."
    $flashMarker = Get-BuildVariantMarker $flashExecutable
    Assert-True ($flashMarker -eq "False") "BuildVariant.NativeRuffle is '$flashMarker' in the Flash executable."
    Write-Pass "app\bin\$testConfiguration keeps Flash.ocx, Ruffle\ and its Flash COM manifest, has no RuffleNative, and its marker is False."
}
else {
    Write-Host "SKIP: app\bin\$testConfiguration\$flashExecutableName not found; Flash-output positive controls not run." -ForegroundColor Yellow
}

Write-Host "Native Ruffle build variant checks passed." -ForegroundColor Green
