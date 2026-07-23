param(
    [string]$ZipPath = "",
    [string]$ExpectedVersion = "",
    [int]$TimeoutSeconds = 20
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version 3.0

$repoRoot = [IO.Path]::GetFullPath((Resolve-Path (Join-Path $PSScriptRoot "..")).Path)
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot "artifacts"))
if ([string]::IsNullOrWhiteSpace($ZipPath)) {
    $ZipPath = Join-Path $artifactsRoot "release\wsr-windows-sound-recorder-win-x64.zip"
} elseif (-not [IO.Path]::IsPathRooted($ZipPath)) {
    $ZipPath = Join-Path $repoRoot $ZipPath
}
$ZipPath = [IO.Path]::GetFullPath($ZipPath)

if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
    throw "Packaged application ZIP was not found: $ZipPath"
}
if ($TimeoutSeconds -lt 1 -or $TimeoutSeconds -gt 120) {
    throw "TimeoutSeconds must be between 1 and 120."
}

$smokeRoot = [IO.Path]::GetFullPath((Join-Path $artifactsRoot "package-smoke"))
$expectedPrefix = $artifactsRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (-not $smokeRoot.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to prepare a smoke-test path outside the repository artifacts directory: $smokeRoot"
}

if (Test-Path -LiteralPath $smokeRoot) {
    Remove-Item -LiteralPath $smokeRoot -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $smokeRoot | Out-Null
Expand-Archive -LiteralPath $ZipPath -DestinationPath $smokeRoot

$executable = Join-Path $smokeRoot "WSR.Windows.exe"
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Packaged application smoke test failed: WSR.Windows.exe is missing."
}

$versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable)
$productVersion = $versionInfo.ProductVersion
if ([string]::IsNullOrWhiteSpace($productVersion)) {
    throw "Packaged application smoke test failed: ProductVersion is empty."
}

if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion)) {
    $normalizedExpected = $ExpectedVersion.Trim()
    if ($normalizedExpected.StartsWith("v", [StringComparison]::OrdinalIgnoreCase)) {
        $normalizedExpected = $normalizedExpected.Substring(1)
    }
    if (-not $productVersion.StartsWith($normalizedExpected, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Packaged ProductVersion '$productVersion' does not match expected version '$normalizedExpected'."
    }
}

$process = Start-Process -FilePath $executable -ArgumentList "--smoke-test" -PassThru -WindowStyle Hidden
try {
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        try { $process.Kill($true) } catch { }
        throw "Packaged application smoke test timed out after $TimeoutSeconds seconds."
    }
    if ($process.ExitCode -ne 0) {
        throw "Packaged application smoke test exited with code $($process.ExitCode)."
    }
} finally {
    $process.Dispose()
}

Write-Host "Packaged application smoke test passed. ProductVersion: $productVersion"
